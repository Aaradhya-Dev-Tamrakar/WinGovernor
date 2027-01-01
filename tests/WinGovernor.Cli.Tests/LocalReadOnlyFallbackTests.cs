using System.Text.Json;
using WinGovernor.Core;

namespace WinGovernor.Cli.Tests;

public sealed class LocalReadOnlyFallbackTests
{
    [Fact]
    public void ListRecentHangs_MissingFile_ReturnsMissing()
    {
        string nonExistent = Path.Combine(Path.GetTempPath(), $"wg-missing-{Guid.NewGuid():N}", "hung_process_log.jsonl");
        var fallback = new LocalReadOnlyFallback(nonExistent);

        HangHistoryDto result = fallback.ListRecentHangs(10);

        Assert.Equal("missing", result.Status);
        Assert.Empty(result.Records);
        Assert.Equal(0, result.SkippedEntries);
    }

    [Fact]
    public void ListRecentHangs_PartialAndDuplicateEntries_DedupsOrdersAndOmitsExecutablePath()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wg-hangs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string logPath = Path.Combine(tempDir, "hung_process_log.jsonl");

        try
        {
            string[] lines =
            [
                // Initial hang detection for PID 100 with sensitive executablePath field
                """{"timestamp":"2026-06-01T10:00:00Z","pid":100,"processName":"editor","executablePath":"C:\\SecretUser\\Apps\\editor.exe","hangDurationSeconds":5.0,"recovered":false,"killedByUser":false,"exited":false}""",
                // Malformed JSON line (must be skipped -> status = partial)
                """{not valid json""",
                // Invalid PID line (must be skipped)
                """{"timestamp":"2026-06-01T10:01:00Z","pid":0,"processName":"bad","hangDurationSeconds":1.0}""",
                // End-of-episode update for same (PID 100, Timestamp) -> latest update wins
                """{"timestamp":"2026-06-01T10:00:00Z","pid":100,"processName":"editor","executablePath":"C:\\SecretUser\\Apps\\editor.exe","hangDurationSeconds":14.2,"recovered":true,"recoveredAt":"2026-06-01T10:00:14Z","killedByUser":false,"exited":false}""",
                // Newer episode for PID 200
                """{"timestamp":"2026-06-01T10:05:00Z","pid":200,"processName":"browser","executablePath":"C:\\SecretUser\\Apps\\browser.exe","hangDurationSeconds":8.5,"recovered":false,"killedByUser":true,"exited":true}"""
            ];
            File.WriteAllLines(logPath, lines);

            var fallback = new LocalReadOnlyFallback(logPath);
            HangHistoryDto history = fallback.ListRecentHangs(10);

            Assert.Equal("partial", history.Status);
            Assert.Equal(2, history.SkippedEntries);
            Assert.Equal(2, history.Records.Length);

            // Ordered descending by timestamp
            Assert.Equal(200, history.Records[0].Pid);
            Assert.True(history.Records[0].KilledByUser);

            Assert.Equal(100, history.Records[1].Pid);
            Assert.True(history.Records[1].Recovered);
            Assert.Equal(14.2, history.Records[1].HangDurationSeconds);

            // Serialized output must never contain executablePath
            string json = JsonSerializer.Serialize(history, IpcJson.Options);
            Assert.DoesNotContain("SecretUser", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("executablePath", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task OfflineClient_ReadOnlyFallsBack_MutationsAndTweaksReturnNotRunning()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wg-offline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string logPath = Path.Combine(tempDir, "hung_process_log.jsonl");

        try
        {
            string missingPipe = $"WinGovernor.Missing.{Guid.NewGuid():N}";
            var ipcClient = new NamedPipeIpcClient(missingPipe, connectTimeoutMs: 120, requestTimeoutMs: 1000);
            var fallback = new LocalReadOnlyFallback(logPath, cpuSampleDelayMs: 30);
            var client = new WinGovernorClient(ipcClient, fallback);

            ClientCallResult<MemoryStatusDto> mem = await client.GetMemoryStatusAsync();
            Assert.Equal(ClientSources.LocalFallback, mem.Source);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(mem.Data.TotalPhysicalBytes > 0);
            }

            ClientCallResult<HangHistoryDto> hangs = await client.ListRecentHangsAsync(5);
            Assert.Equal(ClientSources.LocalFallback, hangs.Source);
            Assert.Equal("missing", hangs.Data.Status);

            ClientCallResult<PowerPlanListDto> plans = await client.ListPowerPlansAsync();
            Assert.Equal(ClientSources.LocalFallback, plans.Source);

            ClientCallResult<CpuStatusDto> cpu = await client.GetCpuStatusAsync(3);
            Assert.Equal(ClientSources.LocalFallback, cpu.Source);
            Assert.All(cpu.Data.TopHogs, hog =>
            {
                Assert.False(hog.IsForeground);
                Assert.DoesNotContain("\\", hog.Name);
                Assert.DoesNotContain(":", hog.Name);
            });

            ClientCallResult<SystemStatusDto> status = await client.GetSystemStatusAsync();
            Assert.Equal(ClientSources.LocalFallback, status.Source);
            Assert.False(status.Data.AppRunning);
            Assert.False(status.Data.LocalIpcControlEnabled);
            Assert.Equal("None", status.Data.ActiveBoostProfile);
            Assert.Equal(0, status.Data.ActiveHangCount);

            // Tweaks list and all mutating commands MUST NOT fall back -> NotRunning
            IpcClientException tweaksEx = await Assert.ThrowsAsync<IpcClientException>(() => client.ListTweaksAsync());
            Assert.Equal(IpcErrorCodes.NotRunning, tweaksEx.Error.Code);

            IpcClientException ramEx = await Assert.ThrowsAsync<IpcClientException>(() => client.PurgeRamAsync("standby"));
            Assert.Equal(IpcErrorCodes.NotRunning, ramEx.Error.Code);

            IpcClientException boostEx = await Assert.ThrowsAsync<IpcClientException>(() => client.SetBoostProfileAsync("game"));
            Assert.Equal(IpcErrorCodes.NotRunning, boostEx.Error.Code);

            IpcClientException cpuTameEx = await Assert.ThrowsAsync<IpcClientException>(() => client.TameCpuHogsAsync(4.0));
            Assert.Equal(IpcErrorCodes.NotRunning, cpuTameEx.Error.Code);

            IpcClientException powerEx = await Assert.ThrowsAsync<IpcClientException>(() => client.SetPowerPlanAsync("Balanced"));
            Assert.Equal(IpcErrorCodes.NotRunning, powerEx.Error.Code);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
