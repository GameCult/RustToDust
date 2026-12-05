using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace RustToDust.DirectoryService
{
    public static class DirectoryApp
    {
        public static WebApplication Build(string[] args, DirectoryRegistryOptions? options = null)
        {
            var builder = WebApplication.CreateBuilder(args);
            var resolvedOptions = options ?? new DirectoryRegistryOptions();
            var registry = new DirectoryRegistry(resolvedOptions);

            builder.Services.AddSingleton(resolvedOptions);
            builder.Services.AddSingleton(registry);
            builder.Services.AddHostedService<DirectoryReaperService>();
            builder.Services.Configure<ForwardedHeadersOptions>(opts =>
            {
                opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                opts.KnownNetworks.Clear();
                opts.KnownProxies.Clear();
                opts.KnownProxies.Add(IPAddress.Loopback);
                opts.KnownProxies.Add(IPAddress.IPv6Loopback);
            });

            var app = builder.Build();
            app.UseForwardedHeaders();

            app.MapGet("/healthz", (DirectoryRegistry reg) =>
                Results.Ok(new { status = "ok", activeServers = reg.Count }));

            app.MapGet("/api/v1/servers", (HttpContext ctx, DirectoryRegistry reg) =>
            {
                IPAddress callerIp = ResolveCallerIp(ctx);
                var result = reg.ListServers(callerIp);
                return result.Status switch
                {
                    DirectoryOpStatus.Ok => Results.Ok(result.Value),
                    DirectoryOpStatus.TooManyRequests => Results.StatusCode(StatusCodes.Status429TooManyRequests),
                    _ => Results.BadRequest(new { error = result.Error })
                };
            });

            app.MapPost("/api/v1/servers/heartbeat", (HttpContext ctx, DirectoryHeartbeatRequest req, DirectoryRegistry reg) =>
            {
                IPAddress callerIp = ResolveCallerIp(ctx);
                var result = reg.UpsertHeartbeat(req, callerIp);
                return result.Status switch
                {
                    DirectoryOpStatus.Ok => Results.Ok(result.Value),
                    DirectoryOpStatus.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    DirectoryOpStatus.Conflict => Results.Conflict(new { error = result.Error }),
                    DirectoryOpStatus.TooManyRequests => Results.StatusCode(StatusCodes.Status429TooManyRequests),
                    DirectoryOpStatus.ServiceUnavailable => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
                    _ => Results.BadRequest(new { error = result.Error })
                };
            });

            app.MapDelete("/api/v1/servers/{serverId:guid}", (HttpContext ctx, Guid serverId, DirectoryRegistry reg) =>
            {
                string? token = ExtractLeaseToken(ctx);
                var result = reg.DeleteServer(serverId, token);
                return result.Status switch
                {
                    DirectoryOpStatus.NoContent => Results.NoContent(),
                    DirectoryOpStatus.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    DirectoryOpStatus.NotFound => Results.NotFound(new { error = result.Error }),
                    _ => Results.BadRequest(new { error = result.Error })
                };
            });

            return app;
        }

        private static IPAddress ResolveCallerIp(HttpContext ctx)
        {
            IPAddress remote = ctx.Connection.RemoteIpAddress ?? IPAddress.Loopback;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();

            // Only trust X-Real-IP when the immediate TCP peer is loopback (e.g. local nginx).
            if (IPAddress.IsLoopback(remote) &&
                ctx.Request.Headers.TryGetValue("X-Real-IP", out var realIpValues))
            {
                string raw = realIpValues.ToString().Trim();
                if (IPAddress.TryParse(raw, out var parsed))
                {
                    return parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
                }
            }

            return remote;
        }

        private static string? ExtractLeaseToken(HttpContext ctx)
        {
            if (ctx.Request.Headers.TryGetValue("X-Lease-Token", out var headerVal))
            {
                string t = headerVal.ToString().Trim();
                if (!string.IsNullOrEmpty(t)) return t;
            }
            if (ctx.Request.Headers.TryGetValue("Authorization", out var authVal))
            {
                string auth = authVal.ToString().Trim();
                if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    string t = auth.Substring("Bearer ".Length).Trim();
                    if (!string.IsNullOrEmpty(t)) return t;
                }
            }
            if (ctx.Request.Query.TryGetValue("leaseToken", out var queryVal))
            {
                string t = queryVal.ToString().Trim();
                if (!string.IsNullOrEmpty(t)) return t;
            }
            return null;
        }
    }

    internal sealed class DirectoryReaperService : BackgroundService
    {
        private readonly DirectoryRegistry _registry;
        private readonly DirectoryRegistryOptions _options;

        public DirectoryReaperService(DirectoryRegistry registry, DirectoryRegistryOptions options)
        {
            _registry = registry;
            _options = options;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            TimeSpan interval = _options.ReaperInterval > TimeSpan.Zero
                ? _options.ReaperInterval
                : TimeSpan.FromSeconds(5);
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    _registry.SweepExpired();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public static class Program
    {
        public static void Main(string[] args)
        {
            var app = DirectoryApp.Build(args);
            app.Run();
        }
    }
}
