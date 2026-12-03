using GroupChAIt.McpBridge;
using GroupChAIt.McpBridge.Adapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.AddConsole(options =>
{
  options.LogToStandardErrorThreshold = LogLevel.Trace;
});

builder.Services.AddSingleton(CliBridgeAdapterRegistry.CreateDefault());
builder.Services.AddSingleton(serviceProvider => new BridgeSession(
  serviceProvider.GetRequiredService<CliBridgeAdapterRegistry>(),
  Environment.GetEnvironmentVariable));
builder.Services
  .AddMcpServer()
  .WithStdioServerTransport()
  .WithTools<GroupChAItRoomTools>();

await builder.Build().RunAsync();
