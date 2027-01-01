using System.Text.Json;
using WinGovernor.Core;

namespace WinGovernor.Cli.Tests;

public sealed class CliCommandHandlerTests
{
    [Theory]
    [InlineData(new[] { "--help" }, CliExitCodes.Success)]
    [InlineData(new[] { "-h" }, CliExitCodes.Success)]
    [InlineData(new[] { "--version" }, CliExitCodes.Success)]
    [InlineData(new[] { "--version", "--json" }, CliExitCodes.Success)]
    [InlineData(new string[0], CliExitCodes.UsageError)]
    [InlineData(new[] { "unknown-cmd" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "--pipe" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "--pipe=" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "cpu", "--top", "0" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "cpu", "--top=51" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "hangs", "--limit", "101" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "hangs", "--limit=0" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "boost", "start" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "boost", "start", "none" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "boost", "start", "bogus" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "power", "set" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "ram", "purge", "--mode", "invalid" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "cpu", "tame", "--threshold", "0.5" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "cpu", "tame", "--threshold=96" }, CliExitCodes.UsageError)]
    [InlineData(new[] { "mcp", "--json" }, CliExitCodes.UsageError)]
    public async Task ParseAndValidation_ReturnsExpectedExitCodes(string[] args, int expectedExitCode)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handler = new CliCommandHandler(
            _ => throw new InvalidOperationException("Client should not be called on usage/help/version."),
            stdout,
            stderr,
            (_, _) => Task.FromResult(CliExitCodes.Success));

        int code = await handler.ExecuteAsync(args);

        Assert.Equal(expectedExitCode, code);
    }

    [Fact]
    public async Task GlobalPipeFlag_PassesPipeNameToClientAndMcpRunner()
    {
        string? capturedPipe = null;
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var handler = new CliCommandHandler(
            _ => throw new InvalidOperationException("Not used for mcp"),
            stdout,
            stderr,
            (pipe, _) =>
            {
                capturedPipe = pipe;
                return Task.FromResult(CliExitCodes.Success);
            });

        int exit1 = await handler.ExecuteAsync(["mcp", "--pipe", "Custom.Pipe.One"]);
        Assert.Equal(CliExitCodes.Success, exit1);
        Assert.Equal("Custom.Pipe.One", capturedPipe);

        int exit2 = await handler.ExecuteAsync(["--pipe=Custom.Pipe.Two", "mcp"]);
        Assert.Equal(CliExitCodes.Success, exit2);
        Assert.Equal("Custom.Pipe.Two", capturedPipe);
    }

    [Fact]
    public async Task OfflineMutationsAndTweaks_ReturnNotRunningExitCode4()
    {
        string missingPipe = $"WinGovernor.Cli.Missing.{Guid.NewGuid():N}";
        string missingLog = Path.Combine(Path.GetTempPath(), $"wg-cli-missing-{Guid.NewGuid():N}", "hung_process_log.jsonl");

        CliCommandHandler CreateHandler(StringWriter stdout, StringWriter stderr) =>
            new(
                pipe => new WinGovernorClient(
                    new NamedPipeIpcClient(pipe ?? missingPipe, connectTimeoutMs: 120, requestTimeoutMs: 1000),
                    new LocalReadOnlyFallback(missingLog, cpuSampleDelayMs: 25)),
                stdout,
                stderr,
                (_, _) => Task.FromResult(CliExitCodes.Success));

        string[][] ipcOnlyCommands =
        [
            ["tweaks", "list", "--json"],
            ["tweaks", "--json"],
            ["ram", "purge", "--mode=standby", "--json"],
            ["boost", "start", "game", "--json"],
            ["boost", "stop", "--json"],
            ["cpu", "tame", "--threshold=10", "--json"],
            ["power", "set", "Balanced", "--json"]
        ];

        foreach (string[] cmd in ipcOnlyCommands)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = await CreateHandler(stdout, stderr).ExecuteAsync(cmd);

            Assert.Equal(CliExitCodes.NotRunning, exit);
            Assert.Empty(stdout.ToString().Trim());

            using JsonDocument errDoc = JsonDocument.Parse(stderr.ToString());
            Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(IpcErrorCodes.NotRunning, errDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        // Meanwhile read-only hangs falls back cleanly and returns exit 0
        var roOut = new StringWriter();
        var roErr = new StringWriter();
        int roExit = await CreateHandler(roOut, roErr).ExecuteAsync(["hangs", "--limit=5", "--json"]);
        Assert.Equal(CliExitCodes.Success, roExit);
        Assert.Empty(roErr.ToString().Trim());
        HangHistoryDto? hangs = JsonSerializer.Deserialize<HangHistoryDto>(roOut.ToString(), IpcJson.Options);
        Assert.NotNull(hangs);
        Assert.Equal("missing", hangs.Status);
    }

    [Fact]
    public async Task HumanAndJsonFormatting_WorkAcrossLiveIpcCommands()
    {
        string pipeName = $"WinGovernor.Cli.Fmt.{Guid.NewGuid():N}";
        var backend = new FakeGovernorBackend { LocalIpcControlEnabled = true };
        var router = new IpcMethodRouter(backend, () => backend.LocalIpcControlEnabled);
        using var server = new NamedPipeIpcServer(pipeName, router, maxConcurrentInstances: 2);
        server.Start();

        CliCommandHandler CreateHandler(StringWriter stdout, StringWriter stderr) =>
            new(
                pipe => new WinGovernorClient(new NamedPipeIpcClient(pipe ?? pipeName, 2000, 5000)),
                stdout,
                stderr,
                (_, _) => Task.FromResult(CliExitCodes.Success));

        // Human-readable status output
        var humanOut = new StringWriter();
        var humanErr = new StringWriter();
        int humanExit = await CreateHandler(humanOut, humanErr).ExecuteAsync(["status", "--pipe", pipeName]);
        Assert.Equal(CliExitCodes.Success, humanExit);
        Assert.Contains("WinGovernor Status (ipc)", humanOut.ToString());
        Assert.Contains("Yes (v2.7.0)", humanOut.ToString());

        // CamelCase JSON status output
        var jsonOut = new StringWriter();
        var jsonErr = new StringWriter();
        int jsonExit = await CreateHandler(jsonOut, jsonErr).ExecuteAsync(["status", "--pipe", pipeName, "--json"]);
        Assert.Equal(CliExitCodes.Success, jsonExit);
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.Equal("2.7.0", doc.RootElement.GetProperty("appVersion").GetString());
        Assert.True(doc.RootElement.GetProperty("appRunning").GetBoolean());
    }
}
