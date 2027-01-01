using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
using WinGovernor.Services;

namespace WinGovernor.Tests;

public sealed class TurboBoostServiceTests : IDisposable
{
    private readonly string _key = $@"Software\WinGovernor.Tests\{Guid.NewGuid():N}";

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(_key, throwOnMissingSubKey: false);
    }

    [Fact]
    public void BloatProcessNames_excludes_scm_managed_service_processes()
    {
        string[] scmManaged = ["KillerNetworkService", "esrv_svc", "SurSvc"];
        foreach (var name in scmManaged)
        {
            Assert.DoesNotContain(TurboBoostService.BloatProcessNames,
                candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void TryRestoreProcessPriority_prevents_pid_reuse_mutation_and_fails_closed()
    {
        const int pid = 4242;
        const long recordedCreation = 133800000000000000;
        ProcessPriorityClass? applied = null;

        bool restored = TurboBoostService.TryRestoreProcessPriority(
            pid,
            recordedCreation,
            ProcessPriorityClass.Normal,
            _ => recordedCreation,
            (_, p) => applied = p);
        Assert.True(restored);
        Assert.Equal(ProcessPriorityClass.Normal, applied);

        applied = null;
        bool skippedMismatch = TurboBoostService.TryRestoreProcessPriority(
            pid,
            recordedCreation,
            ProcessPriorityClass.Normal,
            _ => recordedCreation + 1,
            (_, p) => applied = p);
        Assert.False(skippedMismatch);
        Assert.Null(applied);

        applied = null;
        bool skippedMissing = TurboBoostService.TryRestoreProcessPriority(
            pid,
            recordedCreation,
            ProcessPriorityClass.Normal,
            _ => null,
            (_, p) => applied = p);
        Assert.False(skippedMissing);
        Assert.Null(applied);
    }

    [Fact]
    public async Task ActivateBoostAsync_rolls_back_paused_services_and_resets_profile_on_failure()
    {
        var restored = new List<string>();
        var profileChanges = new List<BoostProfile>();
        var paused = new PausedServices(
            Registry.CurrentUser,
            _key,
            ["DiagTrack"],
            (name, recordBeforeStop) =>
            {
                recordBeforeStop();
                return true;
            },
            name => restored.Add(name));

        using var ram = new RamOptimizerService(Registry.CurrentUser, _key);
        var boost = new TurboBoostService(
            ram,
            cpuOptimizer: null,
            paused,
            activationStepOverride: _ =>
            {
                Assert.True(paused.Pause("DiagTrack"));
                throw new InvalidOperationException("simulated activation failure");
            });

        boost.OnProfileChanged += profile => profileChanges.Add(profile);

        await Assert.ThrowsAsync<InvalidOperationException>(() => boost.ActivateBoostAsync(BoostProfile.GameMode));

        Assert.Equal(BoostProfile.None, boost.ActiveProfile);
        Assert.Equal(["DiagTrack"], restored);
        Assert.Empty(paused.Names);
        Assert.Equal([BoostProfile.GameMode, BoostProfile.None], profileChanges);
    }
}
