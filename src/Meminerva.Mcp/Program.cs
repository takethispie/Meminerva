using System.Security.Cryptography;
using System.Text;
using Meminerva.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Where the index lives. Override with MEMINERVA_INDEX.
var indexDirectory = Environment.GetEnvironmentVariable("MEMINERVA_INDEX") ?? ".meminerva";

// Two ways to serve, chosen by the environment:
//   stdio (default) - one process per client, which is what a local coding agent does
//   http            - ONE process for many clients, which is what a server deployment needs: the graph is
//                     loaded once instead of once per client, and every client sees a re-index without a restart
var httpUrl = Environment.GetEnvironmentVariable("MEMINERVA_MCP_HTTP");
var token = Environment.GetEnvironmentVariable("MEMINERVA_MCP_TOKEN");

return string.IsNullOrWhiteSpace(httpUrl)
    ? await RunStdioAsync(args, indexDirectory)
    : await RunHttpAsync(args, indexDirectory, httpUrl, token);

static async Task<int> RunStdioAsync(string[] args, string indexDirectory)
{
    // MCP speaks JSON-RPC over stdout, so every log line must go to stderr or it corrupts the stream.
    var builder = Host.CreateApplicationBuilder(args);
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    builder.Services.AddSingleton(new MeminervaIndex(indexDirectory));
    builder.Services
        .AddMcpServer()
        .WithStdioServerTransport()
        .WithToolsFromAssembly();

    await builder.Build().RunAsync();
    return 0;
}

static async Task<int> RunHttpAsync(string[] args, string indexDirectory, string httpUrl, string? token)
{
    // An unauthenticated HTTP endpoint hands the whole codebase to anyone who can reach the port. Loopback-only
    // is tolerable while setting things up; anything else must carry a token, checked before the server binds
    // rather than left to whoever remembers.
    if (string.IsNullOrWhiteSpace(token) && !IsLoopback(httpUrl))
    {
        Console.Error.WriteLine(
            $"Refusing to serve {httpUrl} without MEMINERVA_MCP_TOKEN: every client that can reach this port " +
            "would be able to read the entire indexed codebase. Set a token, or bind to 127.0.0.1.");
        return 1;
    }

    var builder = WebApplication.CreateBuilder(args);
    // Kestrel reads ASPNETCORE_URLS/urls, not our variable: without this the address we were told to serve on is
    // ignored and the server binds the default port instead, which either fails or - worse - serves somewhere
    // nobody is looking.
    builder.WebHost.UseUrls(httpUrl);
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.AddSingleton(new MeminervaIndex(indexDirectory));
    builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly();

    var app = builder.Build();

    if (!string.IsNullOrWhiteSpace(token))
    {
        var expected = Encoding.UTF8.GetBytes(token);
        app.Use(async (context, next) =>
        {
            var offered = context.Request.Headers.Authorization.ToString();
            var presented = offered.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? offered["Bearer ".Length..].Trim()
                : string.Empty;

            // Fixed-time comparison: a token check that leaks how much of the token matched, over enough
            // requests, is a token check an attacker can walk.
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("unauthorized");
                return;
            }

            await next();
        });
    }

    app.MapMcp();
    Console.Error.WriteLine($"Meminerva MCP over HTTP on {httpUrl}, index '{indexDirectory}', " +
                            (string.IsNullOrWhiteSpace(token) ? "no token (loopback only)" : "token required"));

    await app.RunAsync();
    return 0;
}

static bool IsLoopback(string url) =>
    url.Contains("127.0.0.1", StringComparison.Ordinal)
    || url.Contains("localhost", StringComparison.OrdinalIgnoreCase)
    || url.Contains("[::1]", StringComparison.Ordinal);
