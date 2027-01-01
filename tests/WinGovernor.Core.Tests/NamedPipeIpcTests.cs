using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using WinGovernor.Core;

namespace WinGovernor.Core.Tests;

public sealed class NamedPipeIpcTests
{
    [Fact]
    public async Task EndToEnd_ServerAndClient_RoundtripsReadAndMutatingCalls()
    {
        string pipeName = $"WinGovernor.Test.{Guid.NewGuid():N}";
        bool controlEnabled = false;
        var backend = new IpcMethodRouterTests.FakeBackend();
        var router = new IpcMethodRouter(backend, () => controlEnabled);

        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 4);
        server.Start();
        server.Start(); // Idempotent start check

        var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 2000, requestTimeoutMs: 5000);

        SystemStatusDto status = await client.SendTypedAsync<SystemStatusDto>(IpcMethods.SystemStatus);
        Assert.Equal("2.7.0", status.AppVersion);
        Assert.True(status.AppRunning);

        // Fail-closed while controlEnabled == false
        IpcClientException disabledEx = await Assert.ThrowsAsync<IpcClientException>(() =>
            client.SendTypedAsync<RamPurgeResultDto>(IpcMethods.RamPurge, new { mode = "standby" }));
        Assert.Equal(IpcErrorCodes.ControlDisabled, disabledEx.Error.Code);

        // Enable control and verify mutating call succeeds
        controlEnabled = true;
        BoostSetResultDto boost = await client.SendTypedAsync<BoostSetResultDto>(
            IpcMethods.BoostSet,
            new { profile = "work" });
        Assert.True(boost.Succeeded);
        Assert.Equal("WorkMode", boost.ActiveProfile);
    }

    [Fact]
    public async Task EndToEnd_ConcurrentClients_AllSucceed()
    {
        string pipeName = $"WinGovernor.Test.{Guid.NewGuid():N}";
        var backend = new IpcMethodRouterTests.FakeBackend();
        var router = new IpcMethodRouter(backend, () => true);

        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 4);
        server.Start();

        var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 5000, requestTimeoutMs: 5000);

        Task<CpuStatusDto>[] tasks = Enumerable.Range(1, 16)
            .Select(i => client.SendTypedAsync<CpuStatusDto>(IpcMethods.CpuStatus, new { topCount = i }))
            .ToArray();

        CpuStatusDto[] results = await Task.WhenAll(tasks);

        Assert.Equal(16, results.Length);
        Assert.All(results, r => Assert.NotEmpty(r.TopHogs));
    }

    [Fact]
    public async Task Client_MissingPipe_ReturnsNotRunning()
    {
        string missingPipe = $"WinGovernor.Test.Missing.{Guid.NewGuid():N}";
        var client = new NamedPipeIpcClient(missingPipe, connectTimeoutMs: 250, requestTimeoutMs: 1000);

        IpcResponse response = await client.SendAsync(IpcMethods.SystemStatus);

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCodes.NotRunning, response.Error?.Code);
    }

    [Fact]
    public async Task Client_SlowBackend_ReturnsTimeout()
    {
        string pipeName = $"WinGovernor.Test.{Guid.NewGuid():N}";
        var backend = new IpcMethodRouterTests.FakeBackend { Delay = TimeSpan.FromSeconds(2) };
        var router = new IpcMethodRouter(backend, () => true);

        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 2);
        server.Start();

        var client = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 2000, requestTimeoutMs: 150);

        IpcResponse response = await client.SendAsync(IpcMethods.SystemStatus);

        Assert.False(response.Ok);
        Assert.Equal(IpcErrorCodes.Timeout, response.Error?.Code);
    }

    [Fact]
    public async Task EndToEnd_PersistentConnection_HandlesMultipleRequestsAndMalformedFrameRecovery()
    {
        string pipeName = $"WinGovernor.Test.{Guid.NewGuid():N}";
        var backend = new IpcMethodRouterTests.FakeBackend();
        var router = new IpcMethodRouter(backend, () => true);

        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 2);
        server.Start();

        PipeOptions pipeOptions = OperatingSystem.IsWindows()
            ? PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            : PipeOptions.Asynchronous;

        await using (var rawClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, pipeOptions))
        {
            await rawClient.ConnectAsync(2000);

            await IpcFraming.WriteMessageAsync(rawClient, new IpcRequest(1, IpcMethods.MemoryStatus, RequestId: "m1"));
            IpcResponse? r1 = await IpcFraming.ReadMessageAsync<IpcResponse>(rawClient);
            Assert.NotNull(r1);
            Assert.True(r1.Ok);
            Assert.Equal("m1", r1.RequestId);

            await IpcFraming.WriteMessageAsync(rawClient, new IpcRequest(1, IpcMethods.BoostStatus, RequestId: "m2"));
            IpcResponse? r2 = await IpcFraming.ReadMessageAsync<IpcResponse>(rawClient);
            Assert.NotNull(r2);
            Assert.True(r2.Ok);
            Assert.Equal("m2", r2.RequestId);
        }

        // Send a malformed JSON frame and ensure server replies InvalidRequest and stays healthy.
        await using (var badClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, pipeOptions))
        {
            await badClient.ConnectAsync(2000);
            byte[] badPayload = Encoding.UTF8.GetBytes("{invalid");
            byte[] frame = new byte[4 + badPayload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), badPayload.Length);
            badPayload.CopyTo(frame.AsSpan(4));
            await badClient.WriteAsync(frame);
            await badClient.FlushAsync();

            IpcResponse? badResp = await IpcFraming.ReadMessageAsync<IpcResponse>(badClient);
            Assert.NotNull(badResp);
            Assert.False(badResp.Ok);
            Assert.Equal(IpcErrorCodes.InvalidRequest, badResp.Error?.Code);
        }

        var healthyClient = new NamedPipeIpcClient(pipeName, connectTimeoutMs: 2000, requestTimeoutMs: 5000);
        PowerPlanListDto plans = await healthyClient.SendTypedAsync<PowerPlanListDto>(IpcMethods.PowerList);
        Assert.Single(plans.Plans);

        server.Dispose();
        server.Dispose(); // Idempotent dispose check
    }

    [Fact]
    public void CreatePipeSecurity_Windows_EnforcesHardenedAclInvariants()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        VerifyWindowsPipeSecurity();
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyWindowsPipeSecurity()
    {
        PipeSecurity security = NamedPipeIpcServer.CreatePipeSecurity();
        List<PipeAccessRule> rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .OfType<PipeAccessRule>()
            .ToList();

        SecurityIdentifier currentUserSid = WindowsIdentity.GetCurrent().User!;
        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var localSystemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var authenticatedUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var builtinUsersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(networkSid) &&
            r.AccessControlType == AccessControlType.Deny &&
            (r.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(currentUserSid) &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite &&
            (r.PipeAccessRights & PipeAccessRights.CreateNewInstance) == 0);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(adminsSid) &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl);

        Assert.Contains(rules, r =>
            r.IdentityReference.Equals(localSystemSid) &&
            r.AccessControlType == AccessControlType.Allow &&
            (r.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl);

        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(worldSid));
        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(authenticatedUsersSid));
        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(builtinUsersSid));

        SecurityIdentifier? owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        Assert.Equal(currentUserSid, owner);

        Assert.True(NamedPipeIpcClient.IsTrustedPipeOwner(currentUserSid, currentUserSid));
        Assert.True(NamedPipeIpcClient.IsTrustedPipeOwner(adminsSid, currentUserSid));
        Assert.True(NamedPipeIpcClient.IsTrustedPipeOwner(localSystemSid, currentUserSid));
        Assert.False(NamedPipeIpcClient.IsTrustedPipeOwner(null, currentUserSid));
        Assert.False(NamedPipeIpcClient.IsTrustedPipeOwner(worldSid, currentUserSid));
        Assert.False(NamedPipeIpcClient.IsTrustedPipeOwner(networkSid, currentUserSid));
        Assert.False(NamedPipeIpcClient.IsTrustedPipeOwner(builtinUsersSid, currentUserSid));
    }
}
