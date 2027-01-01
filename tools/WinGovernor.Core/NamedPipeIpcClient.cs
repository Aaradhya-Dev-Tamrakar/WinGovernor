using System.IO.Pipes;
using System.Text.Json;

namespace WinGovernor.Core;

/// <summary>
/// Exception thrown by <see cref="NamedPipeIpcClient.SendTypedAsync{T}"/> when the IPC call returns an error.
/// </summary>
public sealed class IpcClientException : Exception
{
    public IpcError Error { get; }

    public IpcClientException(IpcError error)
        : base(error?.Message ?? "IPC request failed.")
    {
        Error = error ?? throw new ArgumentNullException(nameof(error));
    }
}

/// <summary>
/// Client for WinGovernor's local named-pipe IPC endpoint.
/// </summary>
public sealed class NamedPipeIpcClient
{
    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;
    private readonly int _requestTimeoutMs;

    public string PipeName => _pipeName;

    public NamedPipeIpcClient(
        string? pipeName = null,
        int connectTimeoutMs = IpcProtocol.DefaultConnectTimeoutMs,
        int requestTimeoutMs = IpcProtocol.DefaultRequestTimeoutMs)
    {
        if (connectTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeoutMs), "Connect timeout must be positive.");
        }

        if (requestTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeoutMs), "Request timeout must be positive.");
        }

        _pipeName = string.IsNullOrWhiteSpace(pipeName)
            ? IpcProtocol.GetDefaultPipeName()
            : pipeName;
        _connectTimeoutMs = connectTimeoutMs;
        _requestTimeoutMs = requestTimeoutMs;
    }

    public async Task<IpcResponse> SendAsync(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            throw new ArgumentException("IPC method must be non-empty.", nameof(method));
        }

        string requestId = Guid.NewGuid().ToString("N");

        PipeOptions pipeOptions = OperatingSystem.IsWindows()
            ? PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            : PipeOptions.Asynchronous;

        await using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, pipeOptions);

        try
        {
            await client.ConnectAsync(_connectTimeoutMs, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return CreateErrorResponse(
                IpcErrorCodes.NotRunning,
                "WinGovernor is not running or its local IPC endpoint is unavailable.",
                requestId);
        }
        catch (IOException)
        {
            return CreateErrorResponse(
                IpcErrorCodes.NotRunning,
                "WinGovernor is not running or its local IPC endpoint is unavailable.",
                requestId);
        }
        catch (UnauthorizedAccessException)
        {
            return CreateErrorResponse(
                IpcErrorCodes.ElevationRequired,
                "Access to the WinGovernor local IPC pipe was denied.",
                requestId);
        }

        JsonElement? paramsElement = parameters switch
        {
            null => null,
            JsonElement je => je,
            _ => JsonSerializer.SerializeToElement(parameters, IpcJson.Options)
        };

        var request = new IpcRequest(
            IpcProtocol.ProtocolVersion,
            method,
            paramsElement,
            requestId);

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(_requestTimeoutMs);

        try
        {
            await IpcFraming.WriteMessageAsync(client, request, requestCts.Token).ConfigureAwait(false);
            IpcResponse? response = await IpcFraming.ReadMessageAsync<IpcResponse>(client, requestCts.Token).ConfigureAwait(false);
            if (response is null)
            {
                return CreateErrorResponse(
                    IpcErrorCodes.InternalError,
                    "WinGovernor IPC server closed the connection without sending a response.",
                    requestId);
            }

            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return CreateErrorResponse(
                IpcErrorCodes.Timeout,
                $"IPC request '{method}' timed out after {_requestTimeoutMs} ms.",
                requestId);
        }
        catch (TimeoutException)
        {
            return CreateErrorResponse(
                IpcErrorCodes.Timeout,
                $"IPC request '{method}' timed out.",
                requestId);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return CreateErrorResponse(
                IpcErrorCodes.InternalError,
                $"IPC communication error ({ex.GetType().Name}).",
                requestId);
        }
    }

    public async Task<T> SendTypedAsync<T>(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        IpcResponse response = await SendAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        if (!response.Ok)
        {
            throw new IpcClientException(
                response.Error ?? new IpcError(IpcErrorCodes.InternalError, "IPC request failed without an error payload."));
        }

        if (response.Result is null)
        {
            throw new IpcClientException(
                new IpcError(IpcErrorCodes.InternalError, "IPC response succeeded without a result payload."));
        }

        try
        {
            T? result = response.Result.Value.Deserialize<T>(IpcJson.Options);
            if (result is null)
            {
                throw new IpcClientException(
                    new IpcError(IpcErrorCodes.InternalError, "IPC response result deserialized to null."));
            }

            return result;
        }
        catch (JsonException)
        {
            throw new IpcClientException(
                new IpcError(IpcErrorCodes.InternalError, "Failed to deserialize IPC response payload."));
        }
    }

    private static IpcResponse CreateErrorResponse(string code, string message, string requestId) =>
        new(
            IpcProtocol.ProtocolVersion,
            Ok: false,
            Result: null,
            Error: new IpcError(code, message),
            RequestId: requestId);
}
