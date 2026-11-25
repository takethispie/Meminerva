using Meminerva.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// MCP speaks JSON-RPC over stdout, so every log line must go to stderr or it corrupts the stream.
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

// Where the index lives. Override with MEMINERVA_INDEX.
var indexDirectory = Environment.GetEnvironmentVariable("MEMINERVA_INDEX") ?? ".meminerva";
builder.Services.AddSingleton(new MeminervaIndex(indexDirectory));

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
