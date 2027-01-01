using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace WinGovernor.Core;

/// <summary>
/// Local named-pipe IPC server with hardened Windows ACLs and bounded concurrent listener loops.
/// </summary>
public sealed class NamedPipeIpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly IpcMethodRouter _router;
    private readonly int _maxConcurrentInstances;
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task[]? _listenerTasks;
    private bool _started;
    private int _disposed;

    public string PipeName => _pipeName;

    public NamedPipeIpcServer(
        string pipeName,
        IpcMethodRouter router,
        int maxConcurrentInstances = 4)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Pipe name must be non-empty.", nameof(pipeName));
        }

        ArgumentNullException.ThrowIfNull(router);
        if (maxConcurrentInstances < 1 || maxConcurrentInstances > 64)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentInstances),
                "maxConcurrentInstances must be between 1 and 64.");
        }

        _pipeName = pipeName;
        _router = router;
        _maxConcurrentInstances = maxConcurrentInstances;
    }

    /// <summary>
    /// Creates the hardened Windows pipe security descriptor:
    /// explicit Deny FullControl to NetworkSid, Allow ReadWrite to current user
    /// (without CreateNewInstance to prevent unelevated pipe-instance hijacking),
    /// and Allow FullControl to BuiltinAdministrators and LocalSystem.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();

        SecurityIdentifier currentUserSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Unable to resolve current Windows user SID.");

        // Explicitly bind ownership to the current user SID so elevated UAC tokens
        // (which default to BUILTIN\Administrators) still match the interactive user.
        security.SetOwner(currentUserSid);

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        security.AddAccessRule(new PipeAccessRule(
            currentUserSid,
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return security;
    }

    /// <summary>
    /// Starts bounded background listener loops. Idempotent if already started.
    /// </summary>
    public void Start()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_started)
            {
                return;
            }

            NamedPipeServerStream initialServer = CreateServerStream();

            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;

            var tasks = new Task[_maxConcurrentInstances];
            tasks[0] = Task.Run(() => ListenLoopAsync(0, initialServer, ct), CancellationToken.None);
            for (int i = 1; i < _maxConcurrentInstances; i++)
            {
                int slotIndex = i;
                tasks[i] = Task.Run(() => ListenLoopAsync(slotIndex, null, ct), CancellationToken.None);
            }

            _listenerTasks = tasks;
            _started = true;
        }
    }

    private async Task ListenLoopAsync(
        int slotIndex,
        NamedPipeServerStream? initialServer,
        CancellationToken cancellationToken)
    {
        NamedPipeServerStream? server = initialServer;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (server is null)
                {
                    try
                    {
                        server = CreateServerStream();
                    }
                    catch (UnauthorizedAccessException) when (slotIndex > 0)
                    {
                        // When running unelevated, currentUserSid intentionally lacks CreateNewInstance
                        // so secondary slots exit cleanly while slot 0 continues serving connections.
                        break;
                    }
                    catch (Exception)
                    {
                        if (!await DelayBrieflyAsync(cancellationToken).ConfigureAwait(false))
                        {
                            break;
                        }

                        continue;
                    }
                }

                try
                {
                    await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    await HandleConnectionAsync(server, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (IOException)
                {
                    // Client disconnected or pipe broke; reset below.
                }
                catch (Exception)
                {
                    await DisposePipeAsync(server).ConfigureAwait(false);
                    server = null;
                    if (!await DelayBrieflyAsync(cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    continue;
                }

                // Recycle the existing pipe instance cleanly to avoid transient gaps between clients.
                try
                {
                    server.Disconnect();
                }
                catch (InvalidOperationException)
                {
                    // Already disconnected; safe to reuse.
                }
                catch (Exception)
                {
                    await DisposePipeAsync(server).ConfigureAwait(false);
                    server = null;
                }
            }
        }
        finally
        {
            if (server is not null)
            {
                await DisposePipeAsync(server).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && server.IsConnected)
        {
            IpcRequest? request;
            try
            {
                request = await IpcFraming.ReadMessageAsync<IpcRequest>(server, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                if (server.IsConnected)
                {
                    var invalidResponse = new IpcResponse(
                        IpcProtocol.ProtocolVersion,
                        Ok: false,
                        Result: null,
                        Error: new IpcError(IpcErrorCodes.InvalidRequest, "Malformed IPC request frame."),
                        RequestId: null);
                    try
                    {
                        await IpcFraming.WriteMessageAsync(server, invalidResponse, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore write failure on closing connection.
                    }
                }

                break;
            }

            if (request is null)
            {
                // Clean client EOF.
                break;
            }

            IpcResponse response = await _router.HandleAsync(request, cancellationToken).ConfigureAwait(false);
            await IpcFraming.WriteMessageAsync(server, response, cancellationToken).ConfigureAwait(false);
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        if (OperatingSystem.IsWindows())
        {
            return NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.InOut,
                _maxConcurrentInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                CreatePipeSecurity());
        }

        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            _maxConcurrentInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    private static async Task<bool> DelayBrieflyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task DisposePipeAsync(NamedPipeServerStream server)
    {
        try
        {
            if (server.IsConnected)
            {
                server.Disconnect();
            }
        }
        catch
        {
            // Ignore disconnect races during cleanup.
        }

        try
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore disposal races during cleanup.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancellationTokenSource? cts;
        Task[]? tasks;

        lock (_stateLock)
        {
            cts = _cts;
            tasks = _listenerTasks;
            _cts = null;
            _listenerTasks = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation exceptions on shutdown.
            }
        }

        if (tasks is { Length: > 0 })
        {
            try
            {
                Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Shutdown should never throw or hang indefinitely.
            }
        }

        cts?.Dispose();
    }
}
