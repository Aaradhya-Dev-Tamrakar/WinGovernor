using System.Text.Json;
using WinGovernor.Core;

namespace WinGovernor.Core.Tests;

public sealed class IpcMethodRouterTests
{
    private static readonly DateTimeOffset FixedNow = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid BalancedPlanId = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");

    [Fact]
    public void IpcProtocol_GetDefaultPipeName_SanitizesSid()
    {
        Assert.Equal("WinGovernor.Ipc.v1.S-1-5-21-1000", IpcProtocol.GetDefaultPipeName("S-1-5-21-1000"));
        Assert.Equal("WinGovernor.Ipc.v1.user_name_1", IpcProtocol.GetDefaultPipeName("user/name\\1"));
        Assert.StartsWith("WinGovernor.Ipc.v1.", IpcProtocol.GetDefaultPipeName());
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("", false, false)]
    [InlineData("unknown.method", false, false)]
    [InlineData("SYSTEM.STATUS", false, false)]
    [InlineData(IpcMethods.SystemStatus, true, false)]
    [InlineData(IpcMethods.MemoryStatus, true, false)]
    [InlineData(IpcMethods.CpuStatus, true, false)]
    [InlineData(IpcMethods.HangsList, true, false)]
    [InlineData(IpcMethods.BoostStatus, true, false)]
    [InlineData(IpcMethods.PowerList, true, false)]
    [InlineData(IpcMethods.TweaksList, true, false)]
    [InlineData(IpcMethods.RamPurge, true, true)]
    [InlineData(IpcMethods.BoostSet, true, true)]
    [InlineData(IpcMethods.CpuTame, true, true)]
    [InlineData(IpcMethods.PowerSet, true, true)]
    public void IpcMethods_ClassificationIsExact(string? method, bool expectedKnown, bool expectedMutating)
    {
        Assert.Equal(expectedKnown, IpcMethods.IsKnownMethod(method));
        Assert.Equal(expectedMutating, IpcMethods.IsMutatingMethod(method));
    }

    [Fact]
    public async Task HandleAsync_NullOrEmptyRequest_ReturnsInvalidRequest()
    {
        var router = new IpcMethodRouter(new FakeBackend(), () => true);

        IpcResponse nullResp = await router.HandleAsync(null);
        Assert.False(nullResp.Ok);
        Assert.Equal(IpcErrorCodes.InvalidRequest, nullResp.Error?.Code);

        IpcResponse emptyMethod = await router.HandleAsync(new IpcRequest(IpcProtocol.ProtocolVersion, "   ", RequestId: "r1"));
        Assert.False(emptyMethod.Ok);
        Assert.Equal(IpcErrorCodes.InvalidRequest, emptyMethod.Error?.Code);
        Assert.Equal("r1", emptyMethod.RequestId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task HandleAsync_ProtocolVersionMismatch_ReturnsUnsupportedProtocolVersion(int version)
    {
        var router = new IpcMethodRouter(new FakeBackend(), () => true);
        IpcResponse resp = await router.HandleAsync(new IpcRequest(version, IpcMethods.SystemStatus, RequestId: "ver"));

        Assert.False(resp.Ok);
        Assert.Equal(IpcErrorCodes.UnsupportedProtocolVersion, resp.Error?.Code);
        Assert.Equal("ver", resp.RequestId);
    }

    [Theory]
    [InlineData("unknown.op")]
    [InlineData("system.shutdown")]
    [InlineData("RAM.PURGE")]
    public async Task HandleAsync_UnknownMethod_ReturnsUnknownMethod(string method)
    {
        var router = new IpcMethodRouter(new FakeBackend(), () => true);
        IpcResponse resp = await router.HandleAsync(new IpcRequest(IpcProtocol.ProtocolVersion, method));

        Assert.False(resp.Ok);
        Assert.Equal(IpcErrorCodes.UnknownMethod, resp.Error?.Code);
    }

    [Theory]
    [InlineData(IpcMethods.RamPurge)]
    [InlineData(IpcMethods.BoostSet)]
    [InlineData(IpcMethods.CpuTame)]
    [InlineData(IpcMethods.PowerSet)]
    public async Task HandleAsync_MutatingMethodsWhenControlDisabled_FailClosedWithControlDisabled(string method)
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => false);

        IpcResponse resp = await router.HandleAsync(new IpcRequest(IpcProtocol.ProtocolVersion, method));

        Assert.False(resp.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, resp.Error?.Code);
        Assert.Contains("Settings", resp.Error?.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, backend.MutatingCallCount);
    }

    [Theory]
    [InlineData(IpcMethods.RamPurge)]
    [InlineData(IpcMethods.BoostSet)]
    [InlineData(IpcMethods.CpuTame)]
    [InlineData(IpcMethods.PowerSet)]
    public async Task HandleAsync_MutatingMethodsWhenControlCheckThrows_FailClosedWithControlDisabled(string method)
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => throw new InvalidOperationException("Registry read failed"));

        IpcResponse resp = await router.HandleAsync(new IpcRequest(IpcProtocol.ProtocolVersion, method));

        Assert.False(resp.Ok);
        Assert.Equal(IpcErrorCodes.ControlDisabled, resp.Error?.Code);
        Assert.Equal(0, backend.MutatingCallCount);
    }

    [Fact]
    public async Task HandleAsync_AllReadOnlyMethodsSucceedEvenWhenControlDisabled()
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => false);

        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.SystemStatus))).Ok);
        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.MemoryStatus))).Ok);
        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuStatus))).Ok);
        Assert.Equal(IpcMethodRouter.DefaultCpuTopCount, backend.LastCpuTopCount);

        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.HangsList))).Ok);
        Assert.Equal(IpcMethodRouter.DefaultHangLimit, backend.LastHangLimit);

        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.BoostStatus))).Ok);
        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.PowerList))).Ok);
        Assert.True((await router.HandleAsync(new IpcRequest(1, IpcMethods.TweaksList))).Ok);
    }

    [Fact]
    public async Task HandleAsync_AllMutatingMethodsSucceedWhenControlEnabled()
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => true);

        IpcResponse ramResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.RamPurge, ToParams(new { mode = "FULL" })));
        Assert.True(ramResp.Ok);
        Assert.Equal("full", backend.LastRamMode);

        IpcResponse ramDefaultResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.RamPurge));
        Assert.True(ramDefaultResp.Ok);
        Assert.Equal("standby", backend.LastRamMode);

        IpcResponse boostResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.BoostSet, ToParams(new { profile = "game" })));
        Assert.True(boostResp.Ok);
        Assert.Equal("GameMode", backend.LastBoostProfile);

        IpcResponse tameResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuTame, ToParams(new { minCpuThreshold = 12.5 })));
        Assert.True(tameResp.Ok);
        Assert.Equal(12.5, backend.LastCpuThreshold);

        IpcResponse tameDefaultResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuTame));
        Assert.True(tameDefaultResp.Ok);
        Assert.Equal(IpcMethodRouter.DefaultCpuThreshold, backend.LastCpuThreshold);

        IpcResponse powerResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.PowerSet, ToParams(new { plan = "  Balanced  " })));
        Assert.True(powerResp.Ok);
        Assert.Equal("Balanced", backend.LastPowerSelector);

        IpcResponse powerAltResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.PowerSet, ToParams(new { planSelector = BalancedPlanId.ToString() })));
        Assert.True(powerAltResp.Ok);
        Assert.Equal(BalancedPlanId.ToString(), backend.LastPowerSelector);
    }

    [Theory]
    [InlineData("none", "None")]
    [InlineData("None", "None")]
    [InlineData("game", "GameMode")]
    [InlineData("GameMode", "GameMode")]
    [InlineData("WORK", "WorkMode")]
    [InlineData("workmode", "WorkMode")]
    [InlineData("study", "StudyMode")]
    [InlineData("StudyMode", "StudyMode")]
    [InlineData("call", "CallMode")]
    [InlineData("CallMode", "CallMode")]
    [InlineData("idle", "IdleMode")]
    [InlineData("IdleMode", "IdleMode")]
    public void NormalizeBoostProfile_AcceptsCanonicalAndAliases(string input, string expected)
    {
        Assert.True(IpcMethodRouter.NormalizeBoostProfile(input, out string canonical));
        Assert.Equal(expected, canonical);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("TurboMode")]
    [InlineData("gaming")]
    public void NormalizeBoostProfile_RejectsUnknownValues(string? input)
    {
        Assert.False(IpcMethodRouter.NormalizeBoostProfile(input, out string canonical));
        Assert.Equal(string.Empty, canonical);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(51)]
    public async Task HandleAsync_CpuStatus_InvalidTopCount_ReturnsInvalidArgument(int topCount)
    {
        var router = new IpcMethodRouter(new FakeBackend(), () => true);
        IpcResponse resp = await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuStatus, ToParams(new { topCount })));
        Assert.False(resp.Ok);
        Assert.Equal(IpcErrorCodes.InvalidArgument, resp.Error?.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public async Task HandleAsync_CpuStatus_BoundaryTopCount_Succeeds(int topCount)
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => true);
        IpcResponse resp = await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuStatus, ToParams(new { topCount })));
        Assert.True(resp.Ok);
        Assert.Equal(topCount, backend.LastCpuTopCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(101)]
    public async Task HandleAsync_HangsList_InvalidLimit_ReturnsInvalidArgument(int limit)
    {
        var router = new IpcMethodRouter(new FakeBackend(), () => true);
        IpcResponse resp = await router.HandleAsync(new IpcRequest(1, IpcMethods.HangsList, ToParams(new { limit })));
        Assert.False(resp.Ok);
        Assert.Equal(IpcErrorCodes.InvalidArgument, resp.Error?.Code);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task HandleAsync_HangsList_BoundaryLimit_Succeeds(int limit)
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => true);
        IpcResponse resp = await router.HandleAsync(new IpcRequest(1, IpcMethods.HangsList, ToParams(new { limit })));
        Assert.True(resp.Ok);
        Assert.Equal(limit, backend.LastHangLimit);
    }

    [Fact]
    public async Task HandleAsync_InvalidMutatingArguments_ReturnsInvalidArgument()
    {
        var router = new IpcMethodRouter(new FakeBackend(), () => true);

        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.RamPurge, ToParams(new { mode = "aggressive" })))).Error?.Code);

        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.BoostSet))).Error?.Code);
        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.BoostSet, ToParams(new { profile = "HyperMode" })))).Error?.Code);

        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuTame, ToParams(new { minCpuThreshold = 0.5 })))).Error?.Code);
        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuTame, ToParams(new { minCpuThreshold = 95.5 })))).Error?.Code);
        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.CpuTame, ToParams(new { minCpuThreshold = "NaN" })))).Error?.Code);

        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.PowerSet))).Error?.Code);
        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.PowerSet, ToParams(new { plan = "   " })))).Error?.Code);

        JsonElement arrayParams = JsonSerializer.SerializeToElement(new[] { 1, 2, 3 }, IpcJson.Options);
        Assert.Equal(IpcErrorCodes.InvalidArgument,
            (await router.HandleAsync(new IpcRequest(1, IpcMethods.SystemStatus, arrayParams))).Error?.Code);
    }

    [Fact]
    public async Task HandleAsync_ExceptionMappingAndSanitization_NeverLeaksPathsOrStackTraces()
    {
        var backend = new FakeBackend();
        var router = new IpcMethodRouter(backend, () => true);

        backend.NextException = new ArgumentException(@"Failed reading C:\Users\example\private.json at WinGovernor.Service.Load()");
        IpcResponse argPathResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.SystemStatus));
        Assert.False(argPathResp.Ok);
        Assert.Equal(IpcErrorCodes.InvalidArgument, argPathResp.Error?.Code);
        Assert.DoesNotContain(@"C:\", argPathResp.Error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private.json", argPathResp.Error.Message, StringComparison.OrdinalIgnoreCase);

        backend.NextException = new ArgumentException("Unknown power plan name.");
        IpcResponse argCleanResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.SystemStatus));
        Assert.Equal(IpcErrorCodes.InvalidArgument, argCleanResp.Error?.Code);
        Assert.Equal("Unknown power plan name.", argCleanResp.Error?.Message);

        backend.NextException = new UnauthorizedAccessException(@"Access denied to C:\Windows\System32\driver.sys");
        IpcResponse authResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.SystemStatus));
        Assert.Equal(IpcErrorCodes.ElevationRequired, authResp.Error?.Code);
        Assert.DoesNotContain(@"C:\", authResp.Error!.Message, StringComparison.OrdinalIgnoreCase);

        backend.NextException = new InvalidOperationException(@"Crash at C:\Repo\SecretFile.cs:42");
        IpcResponse internalResp = await router.HandleAsync(new IpcRequest(1, IpcMethods.SystemStatus));
        Assert.Equal(IpcErrorCodes.InternalError, internalResp.Error?.Code);
        Assert.Equal("Internal error (InvalidOperationException).", internalResp.Error?.Message);
        Assert.DoesNotContain(@"C:\", internalResp.Error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SecretFile", internalResp.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement ToParams(object value) => JsonSerializer.SerializeToElement(value, IpcJson.Options);

    internal sealed class FakeBackend : IWinGovernorBackend
    {
        public int MutatingCallCount { get; private set; }
        public int LastCpuTopCount { get; private set; }
        public int LastHangLimit { get; private set; }
        public string? LastRamMode { get; private set; }
        public string? LastBoostProfile { get; private set; }
        public double LastCpuThreshold { get; private set; }
        public string? LastPowerSelector { get; private set; }
        public Exception? NextException { get; set; }
        public TimeSpan Delay { get; set; } = TimeSpan.Zero;

        private async Task BeforeCallAsync(CancellationToken ct)
        {
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            if (NextException is not null)
            {
                Exception ex = NextException;
                NextException = null;
                throw ex;
            }
        }

        private static MemoryStatusDto SampleMemory() => new(
            "ok",
            FixedNow,
            16UL * 1024 * 1024 * 1024,
            8UL * 1024 * 1024 * 1024,
            8UL * 1024 * 1024 * 1024,
            4UL * 1024 * 1024 * 1024,
            4UL * 1024 * 1024 * 1024,
            50.0,
            25.0,
            25.0);

        public async Task<SystemStatusDto> GetSystemStatusAsync(CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            return new SystemStatusDto(
                "2.7.0",
                true,
                false,
                SampleMemory(),
                18.5,
                "None",
                new PowerPlanDto(BalancedPlanId, "Balanced", true),
                true,
                false,
                false,
                0,
                FixedNow);
        }

        public async Task<MemoryStatusDto> GetMemoryStatusAsync(CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            return SampleMemory();
        }

        public async Task<CpuStatusDto> GetCpuStatusAsync(int topCount, CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            LastCpuTopCount = topCount;
            return new CpuStatusDto(
                22.4,
                [new CpuHogDto(1234, "sample_app", 14.2, false, "Normal")],
                FixedNow);
        }

        public async Task<HangHistoryDto> ListRecentHangsAsync(int limit, CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            LastHangLimit = limit;
            return new HangHistoryDto(
                "ok",
                [new HangRecordDto(FixedNow, 4321, "notepad", 6.5, true, FixedNow.AddSeconds(7), false, false)],
                0);
        }

        public async Task<BoostStatusDto> GetBoostStatusAsync(CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            return new BoostStatusDto("None", ["None", "GameMode", "WorkMode", "StudyMode", "CallMode", "IdleMode"]);
        }

        public async Task<PowerPlanListDto> ListPowerPlansAsync(CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            return new PowerPlanListDto([new PowerPlanDto(BalancedPlanId, "Balanced", true)]);
        }

        public async Task<TweakListDto> ListTweaksAsync(CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            return new TweakListDto([
                new TweakStatusDto("game-dvr", "Disable Game DVR", "Reduces background capture overhead.", "Gaming", true, true)
            ]);
        }

        public async Task<RamPurgeResultDto> PurgeRamAsync(string mode, CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            MutatingCallCount++;
            LastRamMode = mode;
            MemoryStatusDto mem = SampleMemory();
            return new RamPurgeResultDto(mode, true, 512L * 1024 * 1024, mem, mem);
        }

        public async Task<BoostSetResultDto> SetBoostProfileAsync(string profile, CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            MutatingCallCount++;
            LastBoostProfile = profile;
            return new BoostSetResultDto(profile, profile, true);
        }

        public async Task<CpuTameResultDto> TameCpuHogsAsync(double minCpuThreshold, CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            MutatingCallCount++;
            LastCpuThreshold = minCpuThreshold;
            return new CpuTameResultDto(1, 9.5, ["indexer"], "Tamed 1 process.");
        }

        public async Task<PowerSetResultDto> SetPowerPlanAsync(string planSelector, CancellationToken cancellationToken = default)
        {
            await BeforeCallAsync(cancellationToken);
            MutatingCallCount++;
            LastPowerSelector = planSelector;
            return new PowerSetResultDto(new PowerPlanDto(BalancedPlanId, "Balanced", true), true);
        }
    }
}
