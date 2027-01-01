using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WinGovernor.Cli;
using WinGovernor.Core;

var handler = new CliCommandHandler(
    pipeName => new WinGovernorClient(new NamedPipeIpcClient(pipeName), new LocalReadOnlyFallback()),
    Console.Out,
    Console.Error,
    RunMcpServerAsync);

return await handler.ExecuteAsync(args);

static async Task<int> RunMcpServerAsync(string? pipeName, CancellationToken cancellationToken)
{
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = []
    });

    // Keep stdout 100% pure JSON-RPC by routing all logging strictly to stderr.
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });
    builder.Services.Configure<ConsoleLifetimeOptions>(options =>
    {
        options.SuppressStatusMessages = true;
    });

    builder.Services.AddSingleton<ILocalReadOnlyFallback>(_ => new LocalReadOnlyFallback());
    builder.Services.AddSingleton<IWinGovernorClient>(sp =>
        new WinGovernorClient(
            new NamedPipeIpcClient(pipeName),
            sp.GetRequiredService<ILocalReadOnlyFallback>()));

    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new()
            {
                Name = CliCommandHandler.ServerName,
                Version = CliCommandHandler.ServerVersion
            };
        })
        .WithStdioServerTransport()
        .WithTools<WinGovernorMcpTools>();

    await builder.Build().RunAsync(cancellationToken).ConfigureAwait(false);
    return CliExitCodes.Success;
}
