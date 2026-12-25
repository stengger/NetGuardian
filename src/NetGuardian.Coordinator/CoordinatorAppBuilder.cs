using System.Net;
using System.Reflection;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.Coordinator;

public static class CoordinatorAppBuilder
{
    public static WebApplication Build(CoordinatorOptions options)
    {
        var (listenUri, cert, publicUrl, publicCertPin) = options.ValidateAndResolve();
        WebApplication? appRef = null;
        string ResolvePublicUrl()
        {
            if (!publicUrl.EndsWith(":0", StringComparison.Ordinal)) return publicUrl;
            var bound = appRef?.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
            return string.IsNullOrWhiteSpace(bound) ? publicUrl : CoordinatorInvitation.NormalizeServerUrl(bound);
        }

        var store = new CoordinatorStore(options.DataDirectory, ResolvePublicUrl, publicCertPin,
            options.MaxPairs, options.MaxPendingInvites, options.LeaseSeconds, options.Clock);
        var replay = new ReplayNonceCache(options.Clock);
        var ipRateLimiter = new SlidingWindowRateLimiter(options.Clock, options.IpRateLimitPerMinute);
        var principalRateLimiter = new SlidingWindowRateLimiter(options.Clock, options.RateLimitPerMinute);
        var assembly = Assembly.GetExecutingAssembly();
        var version = (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3)
            ?? "0.0.0").Split('+')[0];

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c =>
        {
            c.SingleLine = true;
            c.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ ";
            c.UseUtcTimestamp = true;
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("NetGuardian.Coordinator", LogLevel.Information);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = CoordinatorProtocol.MaxRequestBodyBytes;
            kestrel.Limits.MaxConcurrentConnections = options.MaxConcurrentConnections;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);

            var bindIp = ResolveBindIp(listenUri.Host);
            kestrel.Listen(bindIp, listenUri.Port, listenOptions =>
            {
                if (cert != null)
                {
                    listenOptions.UseHttps(cert, https =>
                    {
                        https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    });
                }
            });
        });

        var app = builder.Build();
        appRef = app;
        var logger = app.Logger;

        // 统一安全响应头与按源 IP 限流（与主体限流独立配置，兼容同 IP/反代一对设备长期稳定运行）。
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["X-Frame-Options"] = "DENY";

            var ipKey = SlidingWindowRateLimiter.RemoteKey(context);
            if (!ipRateLimiter.TryAcquire(ipKey, out var retryAfter))
            {
                context.Response.Headers["Retry-After"] = retryAfter.ToString();
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await WriteJsonAsync(context, new { error = "rate_limited" });
                return;
            }
            await next();
        });

        app.MapGet("/healthz", () => Results.Json(new HealthResponse("ok", CoordinatorProtocol.Version, version), CoordinatorProtocol.StrictJson));

        // ── 管理员接口：严格隔离，仅接受管理员令牌 ──
        app.MapPost("/api/v1/admin/invitations", async (HttpContext ctx) =>
        {
            if (!AuthorizeAdmin(ctx, options, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);
            var (ok, req, bodyStatus, bodyErr) = await ReadBodyAsync<CreateInviteRequest>(ctx);
            if (!ok) return ErrorResult(ctx, bodyStatus, bodyErr);
            try
            {
                var created = store.CreateInvitation(req!.TtlSeconds);
                logger.LogInformation("Admin created invitation {Invite} expiring {Expiry:O}",
                    CoordinatorRedaction.MaskId(created.InviteId), created.ExpiresAtUtc);
                return Results.Json(created, CoordinatorProtocol.StrictJson);
            }
            catch (InvalidOperationException ex)
            {
                return ErrorResult(ctx, StatusCodes.Status503ServiceUnavailable, ex.Message);
            }
        });

        app.MapDelete("/api/v1/admin/invitations/{inviteId:guid}", (HttpContext ctx, Guid inviteId) =>
        {
            if (!AuthorizeAdmin(ctx, options, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);
            var removed = store.CancelInvitation(inviteId);
            logger.LogInformation("Admin cancelled invitation {Invite}: {Removed}", CoordinatorRedaction.MaskId(inviteId), removed);
            return removed ? Results.Json(new RevokeResponse(true), CoordinatorProtocol.StrictJson) : ErrorResult(ctx, 404, "invite_not_found");
        });

        app.MapGet("/api/v1/admin/pairs", (HttpContext ctx) =>
        {
            if (!AuthorizeAdmin(ctx, options, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);
            var offset = int.TryParse(ctx.Request.Query["offset"].FirstOrDefault(), out var o) ? o : 0;
            var limit = int.TryParse(ctx.Request.Query["limit"].FirstOrDefault(), out var l) ? l : CoordinatorProtocol.DefaultPairsPageLimit;
            return Results.Json(store.ListPairs(offset, limit), CoordinatorProtocol.StrictJson);
        });

        app.MapPost("/api/v1/admin/pairs/{pairId:guid}/revoke", (HttpContext ctx, Guid pairId) =>
        {
            if (!AuthorizeAdmin(ctx, options, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);
            var res = store.RevokePairByAdmin(pairId);
            if (res.Ok && res.SnapshotSyncDeferred)
            {
                ctx.Response.Headers["X-NG-Warning"] = "snapshot_sync_deferred";
                logger.LogWarning("Admin revoked pair {Pair} in durable ledger; auxiliary snapshot sync deferred.",
                    CoordinatorRedaction.MaskId(pairId));
            }
            else
            {
                logger.LogInformation("Admin revoked pair {Pair}: ok={Ok}", CoordinatorRedaction.MaskId(pairId), res.Ok);
            }
            return res.Ok ? Results.Json(new RevokeResponse(true), CoordinatorProtocol.StrictJson) : ErrorResult(ctx, res.StatusCode, res.Error!);
        });

        // ── 一次性短效配对接口 ──
        app.MapPost("/api/v1/pairings/join", async (HttpContext ctx) =>
        {
            var replayCheck = ValidateReplay(ctx, replay, "join:" + SlidingWindowRateLimiter.RemoteKey(ctx));
            if (!replayCheck.Allowed) return ErrorResult(ctx, 401, replayCheck.ErrorCode!);
            var (ok, req, bodyStatus, bodyErr) = await ReadBodyAsync<JoinPairingRequest>(ctx);
            if (!ok) return ErrorResult(ctx, bodyStatus, bodyErr);

            var res = store.JoinPairing(req!);
            if (!res.Ok)
            {
                logger.LogWarning("Pairing join rejected for invite {Invite}: {Reason}",
                    CoordinatorRedaction.MaskId(req!.InviteId), res.Error);
                return ErrorResult(ctx, res.StatusCode, res.Error!);
            }
            logger.LogInformation("Pairing slot {Slot} joined invite {Invite} (pair {Pair})",
                res.Response!.SlotIndex, CoordinatorRedaction.MaskId(req!.InviteId), CoordinatorRedaction.MaskId(res.Response.PairId));
            return Results.Json(res.Response, CoordinatorProtocol.StrictJson);
        });

        app.MapGet("/api/v1/pairings/{inviteId:guid}/status", (HttpContext ctx, Guid inviteId) =>
        {
            var token = ReadBearer(ctx);
            if (string.IsNullOrEmpty(token)) return ErrorResult(ctx, 401, "unauthorized");
            var scope = "pair-status:" + CoordinatorProtocol.HashSecretHex(token)[..16];
            var replayCheck = ValidateReplay(ctx, replay, scope);
            if (!replayCheck.Allowed) return ErrorResult(ctx, 401, replayCheck.ErrorCode!);
            if (!principalRateLimiter.TryAcquire("principal:" + scope, out var retryAfter))
            {
                ctx.Response.Headers["Retry-After"] = retryAfter.ToString();
                return ErrorResult(ctx, 429, "rate_limited");
            }

            var res = store.GetPairingStatus(inviteId, token);
            return res.Ok ? Results.Json(res.Response, CoordinatorProtocol.StrictJson) : ErrorResult(ctx, res.StatusCode, res.Error!);
        });

        app.MapPost("/api/v1/pairings/{inviteId:guid}/confirm", async (HttpContext ctx, Guid inviteId) =>
        {
            var token = ReadBearer(ctx);
            if (string.IsNullOrEmpty(token)) return ErrorResult(ctx, 401, "unauthorized");
            var scope = "pair-confirm:" + CoordinatorProtocol.HashSecretHex(token)[..16];
            var replayCheck = ValidateReplay(ctx, replay, scope);
            if (!replayCheck.Allowed) return ErrorResult(ctx, 401, replayCheck.ErrorCode!);
            var (ok, req, bodyStatus, bodyErr) = await ReadBodyAsync<ConfirmPairingRequest>(ctx);
            if (!ok) return ErrorResult(ctx, bodyStatus, bodyErr);

            var res = store.ConfirmPairing(inviteId, token, req!);
            if (!res.Ok) return ErrorResult(ctx, res.StatusCode, res.Error!);
            logger.LogInformation("Pairing confirmation updated for invite {Invite}: state={State}",
                CoordinatorRedaction.MaskId(inviteId), res.Response!.State);
            return Results.Json(res.Response, CoordinatorProtocol.StrictJson);
        });

        // ── 已配对设备接口：严格绑定到 (pairId, deviceToken) ──
        app.MapPost("/api/v1/pairs/{pairId:guid}/sync", async (HttpContext ctx, Guid pairId) =>
        {
            var token = ReadBearer(ctx);
            if (!CheckDeviceReplayAndRate(ctx, store, pairId, token, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);
            var (ok, req, bodyStatus, bodyErr) = await ReadBodyAsync<SyncPairRequest>(ctx);
            if (!ok) return ErrorResult(ctx, bodyStatus, bodyErr);

            var res = store.SyncPair(pairId, token!, req!);
            return res.Ok ? Results.Json(res.Response, CoordinatorProtocol.StrictJson) : ErrorResult(ctx, res.StatusCode, res.Error!);
        });

        app.MapPost("/api/v1/pairs/{pairId:guid}/summaries", async (HttpContext ctx, Guid pairId) =>
        {
            var token = ReadBearer(ctx);
            if (!CheckDeviceReplayAndRate(ctx, store, pairId, token, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);
            var (ok, req, bodyStatus, bodyErr) = await ReadBodyAsync<EncryptedSummaryEnvelope>(ctx);
            if (!ok) return ErrorResult(ctx, bodyStatus, bodyErr);

            var res = store.PostSummary(pairId, token!, req!);
            return res.Ok ? Results.Json(new RevokeResponse(true), CoordinatorProtocol.StrictJson) : ErrorResult(ctx, res.StatusCode, res.Error!);
        });

        app.MapGet("/api/v1/pairs/{pairId:guid}/summaries", (HttpContext ctx, Guid pairId) =>
        {
            var token = ReadBearer(ctx);
            if (!CheckDeviceReplayAndRate(ctx, store, pairId, token, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);

            var res = store.GetSummaries(pairId, token!);
            return res.Ok ? Results.Json(res.Response, CoordinatorProtocol.StrictJson) : ErrorResult(ctx, res.StatusCode, res.Error!);
        });

        app.MapPost("/api/v1/pairs/{pairId:guid}/revoke", (HttpContext ctx, Guid pairId) =>
        {
            var token = ReadBearer(ctx);
            if (!CheckDeviceReplayAndRate(ctx, store, pairId, token, replay, principalRateLimiter, out var errStatus, out var errCode))
                return ErrorResult(ctx, errStatus, errCode);

            var res = store.RevokePairByDevice(pairId, token!);
            if (res.Ok && res.SnapshotSyncDeferred)
            {
                ctx.Response.Headers["X-NG-Warning"] = "snapshot_sync_deferred";
                logger.LogWarning("Device revoked pair {Pair} in durable ledger; auxiliary snapshot sync deferred.",
                    CoordinatorRedaction.MaskId(pairId));
            }
            else if (res.Ok)
            {
                logger.LogInformation("Device revoked pair {Pair}", CoordinatorRedaction.MaskId(pairId));
            }
            return res.Ok ? Results.Json(new RevokeResponse(true), CoordinatorProtocol.StrictJson) : ErrorResult(ctx, res.StatusCode, res.Error!);
        });

        return app;
    }

    private static bool AuthorizeAdmin(
        HttpContext ctx,
        CoordinatorOptions options,
        ReplayNonceCache replay,
        SlidingWindowRateLimiter principalRateLimiter,
        out int statusCode,
        out string errorCode)
    {
        var token = ReadBearer(ctx);
        if (string.IsNullOrEmpty(token) || !CoordinatorProtocol.FixedTimeHashEquals(options.AdminTokenHashHex, token))
        {
            statusCode = StatusCodes.Status401Unauthorized;
            errorCode = "admin_unauthorized";
            return false;
        }
        var replayCheck = ValidateReplay(ctx, replay, "admin");
        if (!replayCheck.Allowed)
        {
            statusCode = StatusCodes.Status401Unauthorized;
            errorCode = replayCheck.ErrorCode!;
            return false;
        }
        if (!principalRateLimiter.TryAcquire("principal:admin", out var retryAfter))
        {
            ctx.Response.Headers["Retry-After"] = retryAfter.ToString();
            statusCode = StatusCodes.Status429TooManyRequests;
            errorCode = "rate_limited";
            return false;
        }
        statusCode = 200;
        errorCode = "";
        return true;
    }

    private static bool CheckDeviceReplayAndRate(
        HttpContext ctx,
        CoordinatorStore store,
        Guid pairId,
        string? token,
        ReplayNonceCache replay,
        SlidingWindowRateLimiter principalRateLimiter,
        out int statusCode,
        out string errorCode)
    {
        if (string.IsNullOrEmpty(token))
        {
            statusCode = 401;
            errorCode = "unauthorized";
            return false;
        }
        var (identified, scope) = store.IdentifyDeviceScope(pairId, token);
        if (!identified)
        {
            var probe = store.GetSummaries(pairId, token);
            statusCode = probe.StatusCode;
            errorCode = probe.Error ?? "unauthorized";
            return false;
        }
        var replayCheck = ValidateReplay(ctx, replay, scope);
        if (!replayCheck.Allowed)
        {
            statusCode = 401;
            errorCode = replayCheck.ErrorCode!;
            return false;
        }
        if (!principalRateLimiter.TryAcquire("principal:" + scope, out var retryAfter))
        {
            ctx.Response.Headers["Retry-After"] = retryAfter.ToString();
            statusCode = 429;
            errorCode = "rate_limited";
            return false;
        }
        statusCode = 200;
        errorCode = "";
        return true;
    }

    private static (bool Allowed, string? ErrorCode) ValidateReplay(HttpContext ctx, ReplayNonceCache replay, string scope) =>
        replay.Validate(scope, ctx.Request.Headers["X-NG-Timestamp"].FirstOrDefault(), ctx.Request.Headers["X-NG-Nonce"].FirstOrDefault());

    private static string? ReadBearer(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        var token = header[7..].Trim();
        return token.Length is >= 16 and <= 256 ? token : null;
    }

    private static async Task<(bool Ok, T? Value, int StatusCode, string Error)> ReadBodyAsync<T>(HttpContext ctx)
    {
        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(ctx.Request.Body, CoordinatorProtocol.StrictJson, ctx.RequestAborted);
            return value == null ? (false, default, 400, "empty_body") : (true, value, 200, "");
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (false, default, 413, "payload_too_large");
        }
        catch (JsonException)
        {
            return (false, default, 400, "invalid_json");
        }
    }

    private static IResult ErrorResult(HttpContext ctx, int statusCode, string error) =>
        Results.Json(new { error }, CoordinatorProtocol.StrictJson, statusCode: statusCode);

    private static Task WriteJsonAsync(HttpContext ctx, object payload)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(ctx.Response.Body, payload, CoordinatorProtocol.StrictJson, ctx.RequestAborted);
    }

    private static IPAddress ResolveBindIp(string host)
    {
        if (host is "0.0.0.0" or "*" or "+") return IPAddress.Any;
        if (host is "::" or "[::]") return IPAddress.IPv6Any;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return IPAddress.Loopback;
        return IPAddress.Parse(host.Trim('[', ']'));
    }
}
