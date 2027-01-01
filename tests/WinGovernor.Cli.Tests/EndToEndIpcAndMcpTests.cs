using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using WinGovernor.Core;

namespace WinGovernor.Cli.Tests;

public sealed class EndToEndIpcAndMcpTests
{
    private static readonly string[] ExpectedToolNames =
    [
        "get_system_status",
        "get_memory_status",
        "get_cpu_status",
        "list_recent_hangs",
        "get_boost_status",
        "list_power_plans",
        "list_tweaks",
        "purge_ram",
        "set_boost_profile",
        "tame_cpu_hogs",
        "set_power_plan"
    ];

    [Fact]
    public async Task EndToEnd_CliAndMcpTools_FailClosedWhenDisabledAndRoundtripAll11MethodsWhenEnabled()
    {
        string pipeName = $"WinGovernor.Cli.E2E.{Guid.NewGuid():N}";
        var backend = new FakeGovernorBackend { LocalIpcControlEnabled = false };
        var router = new IpcMethodRouter(backend, () => backend.LocalIpcControlEnabled);
        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 4);
        server.Start();

        var client = new WinGovernorClient(new NamedPipeIpcClient(pipeName, connectTimeoutMs: 2000, requestTimeoutMs: 5000));
        var mcpTools = new WinGovernorMcpTools(client);

        async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(params string[] args)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var handler = new CliCommandHandler(
                pipe => new WinGovernorClient(new NamedPipeIpcClient(pipe ?? pipeName, 2000, 5000)),
                stdout,
                stderr,
                (_, _) => Task.FromResult(CliExitCodes.Success));
            int exit = await handler.ExecuteAsync([.. args, "--pipe", pipeName, "--json"]);
            return (exit, stdout.ToString(), stderr.ToString());
        }

        // 1. Read-only calls succeed even while LocalIpcControlEnabled == false
        var statusCli = await RunCliAsync("status");
        Assert.Equal(CliExitCodes.Success, statusCli.ExitCode);
        Assert.Equal("2.7.0", JsonSerializer.Deserialize<SystemStatusDto>(statusCli.Stdout, IpcJson.Options)!.AppVersion);

        var memCli = await RunCliAsync("memory");
        Assert.Equal(CliExitCodes.Success, memCli.ExitCode);
        Assert.Equal("ok", JsonSerializer.Deserialize<MemoryStatusDto>(memCli.Stdout, IpcJson.Options)!.Status);

        var cpuCli = await RunCliAsync("cpu", "--top=2");
        Assert.Equal(CliExitCodes.Success, cpuCli.ExitCode);
        Assert.Equal(2, JsonSerializer.Deserialize<CpuStatusDto>(cpuCli.Stdout, IpcJson.Options)!.TopHogs.Length);

        var hangsCli = await RunCliAsync("hangs", "--limit", "5");
        Assert.Equal(CliExitCodes.Success, hangsCli.ExitCode);
        Assert.Single(JsonSerializer.Deserialize<HangHistoryDto>(hangsCli.Stdout, IpcJson.Options)!.Records);

        var boostStatusCli = await RunCliAsync("boost", "status");
        Assert.Equal(CliExitCodes.Success, boostStatusCli.ExitCode);
        Assert.Equal("None", JsonSerializer.Deserialize<BoostStatusDto>(boostStatusCli.Stdout, IpcJson.Options)!.ActiveProfile);

        var powerListCli = await RunCliAsync("power", "list");
        Assert.Equal(CliExitCodes.Success, powerListCli.ExitCode);
        Assert.Equal(2, JsonSerializer.Deserialize<PowerPlanListDto>(powerListCli.Stdout, IpcJson.Options)!.Plans.Length);

        var tweaksCli = await RunCliAsync("tweaks", "list");
        Assert.Equal(CliExitCodes.Success, tweaksCli.ExitCode);
        Assert.Equal(2, JsonSerializer.Deserialize<TweakListDto>(tweaksCli.Stdout, IpcJson.Options)!.Tweaks.Length);

        // 2. Fail-closed verification while LocalIpcControlEnabled == false
        Assert.Equal(CliExitCodes.ControlDisabledOrElevation, (await RunCliAsync("ram", "purge", "--mode", "standby")).ExitCode);
        Assert.Equal(CliExitCodes.ControlDisabledOrElevation, (await RunCliAsync("boost", "start", "game")).ExitCode);
        Assert.Equal(CliExitCodes.ControlDisabledOrElevation, (await RunCliAsync("boost", "stop")).ExitCode);
        Assert.Equal(CliExitCodes.ControlDisabledOrElevation, (await RunCliAsync("cpu", "tame", "--threshold", "5")).ExitCode);
        Assert.Equal(CliExitCodes.ControlDisabledOrElevation, (await RunCliAsync("power", "set", "High performance")).ExitCode);

        McpException ramDisabled = await Assert.ThrowsAsync<McpException>(() => mcpTools.PurgeRamAsync("standby"));
        Assert.Contains("Local CLI & MCP runtime controls", ramDisabled.Message);

        McpException boostDisabled = await Assert.ThrowsAsync<McpException>(() => mcpTools.SetBoostProfileAsync("work"));
        Assert.Contains("Local CLI & MCP runtime controls", boostDisabled.Message);

        McpException tameDisabled = await Assert.ThrowsAsync<McpException>(() => mcpTools.TameCpuHogsAsync(6.0));
        Assert.Contains("Local CLI & MCP runtime controls", tameDisabled.Message);

        McpException powerDisabled = await Assert.ThrowsAsync<McpException>(() => mcpTools.SetPowerPlanAsync("High performance"));
        Assert.Contains("Local CLI & MCP runtime controls", powerDisabled.Message);

        // 3. Enable control and verify full roundtrip for all 11 RPC methods via CLI & MCP tools
        backend.LocalIpcControlEnabled = true;

        var ramCli = await RunCliAsync("ram", "purge", "--mode=full");
        Assert.Equal(CliExitCodes.Success, ramCli.ExitCode);
        Assert.Equal("full", JsonSerializer.Deserialize<RamPurgeResultDto>(ramCli.Stdout, IpcJson.Options)!.Mode);

        var boostStartCli = await RunCliAsync("boost", "start", "study");
        Assert.Equal(CliExitCodes.Success, boostStartCli.ExitCode);
        Assert.Equal("StudyMode", JsonSerializer.Deserialize<BoostSetResultDto>(boostStartCli.Stdout, IpcJson.Options)!.ActiveProfile);

        var boostStopCli = await RunCliAsync("boost", "stop");
        Assert.Equal(CliExitCodes.Success, boostStopCli.ExitCode);
        Assert.Equal("None", JsonSerializer.Deserialize<BoostSetResultDto>(boostStopCli.Stdout, IpcJson.Options)!.ActiveProfile);

        var tameCli = await RunCliAsync("cpu", "tame", "--threshold=12.5");
        Assert.Equal(CliExitCodes.Success, tameCli.ExitCode);
        Assert.Equal(2, JsonSerializer.Deserialize<CpuTameResultDto>(tameCli.Stdout, IpcJson.Options)!.TamedCount);

        var powerSetCli = await RunCliAsync("power", "set", "High performance");
        Assert.Equal(CliExitCodes.Success, powerSetCli.ExitCode);
        Assert.Equal(FakeGovernorBackend.HighPerfGuid, JsonSerializer.Deserialize<PowerSetResultDto>(powerSetCli.Stdout, IpcJson.Options)!.ActivePlan!.Id);

        // MCP tools full 11-method roundtrip
        Assert.Equal("2.7.0", (await mcpTools.GetSystemStatusAsync()).AppVersion);
        Assert.Equal("ok", (await mcpTools.GetMemoryStatusAsync()).Status);
        Assert.Equal(3, (await mcpTools.GetCpuStatusAsync(3)).TopHogs.Length);
        Assert.Single((await mcpTools.ListRecentHangsAsync(5)).Records);
        Assert.Equal("None", (await mcpTools.GetBoostStatusAsync()).ActiveProfile);
        Assert.Equal(2, (await mcpTools.ListPowerPlansAsync()).Plans.Length);
        Assert.Equal(2, (await mcpTools.ListTweaksAsync()).Tweaks.Length);

        RamPurgeResultDto mcpRam = await mcpTools.PurgeRamAsync("standby");
        Assert.True(mcpRam.Succeeded);
        Assert.Equal("standby", mcpRam.Mode);

        BoostSetResultDto mcpBoost = await mcpTools.SetBoostProfileAsync("game");
        Assert.True(mcpBoost.Succeeded);
        Assert.Equal("GameMode", mcpBoost.ActiveProfile);

        CpuTameResultDto mcpTame = await mcpTools.TameCpuHogsAsync(8.0);
        Assert.Equal(2, mcpTame.TamedCount);

        PowerSetResultDto mcpPower = await mcpTools.SetPowerPlanAsync(FakeGovernorBackend.BalancedGuid.ToString());
        Assert.True(mcpPower.Succeeded);
        Assert.Equal(FakeGovernorBackend.BalancedGuid, mcpPower.ActivePlan!.Id);
    }

    [Fact]
    public async Task McpStdioSmokeTest_InitializeAndListTools_EmitsPureJsonRpcWithAll11Tools()
    {
        string pipeName = $"WinGovernor.Mcp.Smoke.{Guid.NewGuid():N}";
        var backend = new FakeGovernorBackend { LocalIpcControlEnabled = false };
        var router = new IpcMethodRouter(backend, () => backend.LocalIpcControlEnabled);
        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 2);
        server.Start();

        string cliDllPath = typeof(CliCommandHandler).Assembly.Location;
        Assert.True(File.Exists(cliDllPath), $"Expected WinGovernor.Cli.dll at {cliDllPath}");

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        psi.ArgumentList.Add(cliDllPath);
        psi.ArgumentList.Add("mcp");
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(pipeName);

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start WinGovernor.Cli mcp.");
        var stderrTask = proc.StandardError.ReadToEndAsync();

        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            // 1. Send initialize request
            await proc.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test-client","version":"1.0.0"}}}""");
            await proc.StandardInput.FlushAsync(timeoutCts.Token);

            string? initLine = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token);
            Assert.NotNull(initLine);

            using (JsonDocument initDoc = JsonDocument.Parse(initLine))
            {
                Assert.Equal("2.0", initDoc.RootElement.GetProperty("jsonrpc").GetString());
                Assert.Equal(1, initDoc.RootElement.GetProperty("id").GetInt32());
                JsonElement serverInfo = initDoc.RootElement.GetProperty("result").GetProperty("serverInfo");
                Assert.Equal("wingovernor", serverInfo.GetProperty("name").GetString());
                Assert.Equal("1.0.0", serverInfo.GetProperty("version").GetString());
            }

            // 2. Send initialized notification + tools/list request
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
            await proc.StandardInput.FlushAsync(timeoutCts.Token);

            string? listLine = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token);
            Assert.NotNull(listLine);

            using (JsonDocument listDoc = JsonDocument.Parse(listLine))
            {
                Assert.Equal("2.0", listDoc.RootElement.GetProperty("jsonrpc").GetString());
                Assert.Equal(2, listDoc.RootElement.GetProperty("id").GetInt32());
                string[] discoveredTools = listDoc.RootElement
                    .GetProperty("result")
                    .GetProperty("tools")
                    .EnumerateArray()
                    .Select(t => t.GetProperty("name").GetString()!)
                    .ToArray();

                Assert.Equal(ExpectedToolNames.Length, discoveredTools.Length);
                foreach (string expectedTool in ExpectedToolNames)
                {
                    Assert.Contains(expectedTool, discoveredTools);
                }
            }

            // 3. Call get_system_status over stdio MCP to verify DI tool activation & live pipe roundtrip
            await proc.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_system_status","arguments":{}}}""");
            await proc.StandardInput.FlushAsync(timeoutCts.Token);

            string? callLine = await proc.StandardOutput.ReadLineAsync(timeoutCts.Token);
            Assert.NotNull(callLine);

            using (JsonDocument callDoc = JsonDocument.Parse(callLine))
            {
                Assert.Equal("2.0", callDoc.RootElement.GetProperty("jsonrpc").GetString());
                Assert.Equal(3, callDoc.RootElement.GetProperty("id").GetInt32());
                JsonElement structured = callDoc.RootElement.GetProperty("result").GetProperty("structuredContent");
                Assert.Equal("2.7.0", structured.GetProperty("appVersion").GetString());
                Assert.True(structured.GetProperty("appRunning").GetBoolean());
            }

            // Close stdin to allow graceful shutdown
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(timeoutCts.Token);
            _ = await stderrTask;
        }
        finally
        {
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore shutdown races.
                }
            }
        }
    }
}
