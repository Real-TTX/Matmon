using System.Text.Json;

namespace Matmon.Host.Services.Api;

/// <summary>
/// Maps the app API (<c>/api/app/v1</c>, Primary only - registered beside <c>/api/v1</c>). Anonymous to the cookie auth: the
/// credential is an app token or the trusted cloud-tunnel assertion (<see cref="AppApi.Authenticate"/>); a plain cookie is
/// never enough. Every answer is no-store. Rate limits: the two sign-in calls <see cref="SignInRateLimit"/> (30/min per
/// address), everything else the instance API's <c>api</c> policy (300/min).
/// </summary>
public static class AppApiEndpoints
{
    public const string SignInRateLimit = "app-signin";

    public static void MapAppApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/app/v1").AllowAnonymous();
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        // ---- device sign-in (no auth: this is how the app GETS its token) ----
        group.MapPost("/device/start", async (HttpContext http, AppDeviceSignIns signIns, IMonitoringWorkspaceStore store) =>
        {
            var (request, bad) = await ReadAsync<AppDeviceStartRequest>(http);
            return bad ?? Answer(AppApi.Start(signIns, request, PublicBase(http, store), DateTimeOffset.UtcNow));
        }).RequireRateLimiting(SignInRateLimit);

        group.MapPost("/device/poll", async (HttpContext http, AppDeviceSignIns signIns, IMonitoringWorkspaceStore store) =>
        {
            var (request, bad) = await ReadAsync<AppDevicePollRequest>(http);
            return bad ?? Answer(new AppApi(store).Poll(signIns, request, DateTimeOffset.UtcNow));
        }).RequireRateLimiting(SignInRateLimit);

        // ---- signed in ----
        group.MapDelete("/device", (HttpContext http, IMonitoringWorkspaceStore store) =>
            WithCaller(http, store, caller => new AppApi(store).Disconnect(caller))).RequireRateLimiting("api");

        group.MapGet("/me", (HttpContext http, IMonitoringWorkspaceStore store) =>
            WithCaller(http, store, caller => AppApi.Me(caller.User))).RequireRateLimiting("api");

        group.MapGet("/status", (HttpContext http, IMonitoringWorkspaceStore store, IDashboardSnapshotProvider dashboard) =>
            WithCaller(http, store, _ => new AppApi(store, dashboard).Status(DateTimeOffset.UtcNow))).RequireRateLimiting("api");

        group.MapGet("/alerts", (HttpContext http, IMonitoringWorkspaceStore store, string? all, string? hours, string? elementId) =>
            WithCaller(http, store, caller =>
                !string.IsNullOrWhiteSpace(elementId) && !Guid.TryParse(elementId, out var _)
                    ? ApiAnswer.Problem(400, "bad_request", "elementId must be an element id (a GUID).")
                    : new AppApi(store).Alerts(
                        all is "true" or "True" or "1",
                        DateTimeOffset.UtcNow,
                        int.TryParse(hours, out var span) ? span : null,
                        Guid.TryParse(elementId, out var id) ? id : null))).RequireRateLimiting("api");

        group.MapGet("/mutes", (HttpContext http, IMonitoringWorkspaceStore store) =>
            WithCaller(http, store, _ => new AppApi(store).MuteList())).RequireRateLimiting("api");

        group.MapGet("/events", (HttpContext http, IMonitoringWorkspaceStore store, string? limit, string? before, string? elementId) =>
            WithCaller(http, store, caller =>
                !string.IsNullOrWhiteSpace(elementId) && !Guid.TryParse(elementId, out var _)
                    ? ApiAnswer.Problem(400, "bad_request", "elementId must be an element id (a GUID).")
                    : new AppApi(store).Events(
                        int.TryParse(limit, out var take) ? take : null,
                        before,
                        Guid.TryParse(elementId, out var id) ? id : null))).RequireRateLimiting("api");

        group.MapGet("/tree", (HttpContext http, IMonitoringWorkspaceStore store, IDashboardSnapshotProvider dashboard) =>
            WithCaller(http, store, _ => new AppApi(store, dashboard).Tree())).RequireRateLimiting("api");

        group.MapGet("/sensors/{id:guid}", (Guid id, HttpContext http, IMonitoringWorkspaceStore store) =>
            WithCaller(http, store, _ => new AppApi(store).Sensor(id, DateTimeOffset.UtcNow))).RequireRateLimiting("api");

        group.MapGet("/sensors/{id:guid}/history", (Guid id, HttpContext http, IMonitoringWorkspaceStore store, int? hours) =>
            WithCaller(http, store, _ => new AppApi(store).History(id, hours, DateTimeOffset.UtcNow))).RequireRateLimiting("api");

        group.MapPost("/alerts/{id:guid}/ack", async (Guid id, HttpContext http, IMonitoringWorkspaceStore store) =>
        {
            var (refusal, caller) = AppApi.Authenticate(store, http.Request.Headers.Authorization, TunnelAutoLogin.IsTrusted(http), http.User);
            if (refusal is not null)
            {
                return Answer(refusal);
            }

            var (request, bad) = await ReadAsync<AppAcknowledgeRequest>(http);
            return bad ?? Answer(new AppApi(store).Acknowledge(caller!.User, id, request?.Note));
        }).RequireRateLimiting("api");

        group.MapPost("/alerts/{id:guid}/mute", async (Guid id, HttpContext http, IMonitoringWorkspaceStore store) =>
        {
            var (refusal, caller) = AppApi.Authenticate(store, http.Request.Headers.Authorization, TunnelAutoLogin.IsTrusted(http), http.User);
            if (refusal is not null)
            {
                return Answer(refusal);
            }

            var (request, bad) = await ReadAsync<AppMuteRequest>(http);
            return bad ?? Answer(new AppApi(store).Mute(caller!.User, id, request?.Minutes));
        }).RequireRateLimiting("api");

        group.MapPost("/elements/{id:guid}/unmute", (Guid id, HttpContext http, IMonitoringWorkspaceStore store) =>
            WithCaller(http, store, caller => new AppApi(store).Unmute(caller.User, id))).RequireRateLimiting("api");

        group.MapPost("/sensors/{id:guid}/check", (Guid id, HttpContext http, IMonitoringWorkspaceStore store, SensorWakeService wake) =>
            WithCaller(http, store, caller => new AppApi(store, null, ids => wake.WakeSensors(ids)).Check(caller.User, id))).RequireRateLimiting("api");

        group.MapPost("/push", async (HttpContext http, IMonitoringWorkspaceStore store) =>
        {
            var (refusal, caller) = AppApi.Authenticate(store, http.Request.Headers.Authorization, TunnelAutoLogin.IsTrusted(http), http.User);
            if (refusal is not null)
            {
                return Answer(refusal);
            }

            var (request, bad) = await ReadAsync<AppPushRequest>(http);
            return bad ?? Answer(new AppApi(store).RegisterPush(caller!.User, request));
        }).RequireRateLimiting("api");

        group.MapDelete("/push", async (HttpContext http, IMonitoringWorkspaceStore store) =>
        {
            var (refusal, caller) = AppApi.Authenticate(store, http.Request.Headers.Authorization, TunnelAutoLogin.IsTrusted(http), http.User);
            if (refusal is not null)
            {
                return Answer(refusal);
            }

            var (request, bad) = await ReadAsync<AppPushRequest>(http);
            return bad ?? Answer(new AppApi(store).RemovePush(caller!.User, request?.Endpoint ?? http.Request.Query["endpoint"]));
        }).RequireRateLimiting("api");

        // anything else under the prefix: a JSON 404 instead of the page pipeline
        group.Map("/{**rest}", () => Answer(ApiAnswer.Problem(404, "not_found", "There is no such call in the app API.")));
    }

    private static IResult WithCaller(HttpContext http, IMonitoringWorkspaceStore store, Func<AppCaller, ApiAnswer> action)
    {
        var (refusal, caller) = AppApi.Authenticate(store, http.Request.Headers.Authorization, TunnelAutoLogin.IsTrusted(http), http.User);
        return Answer(refusal ?? action(caller!));
    }

    private static IResult Answer(ApiAnswer answer) => Results.Json(answer.Body, statusCode: answer.Status);

    /// <summary>The JSON body, or null when there is none; a body that is not JSON is a 400.</summary>
    private static async Task<(T? Body, IResult? Bad)> ReadAsync<T>(HttpContext http) where T : class
    {
        if (http.Request.ContentLength == 0 || (http.Request.ContentLength is null && !http.Request.Headers.ContainsKey("Transfer-Encoding")))
        {
            return (null, null);
        }

        try
        {
            return (await JsonSerializer.DeserializeAsync<T>(http.Request.Body, JsonOptions, http.RequestAborted), null);
        }
        catch (JsonException)
        {
            return (null, Answer(ApiAnswer.Problem(400, "bad_request", "The body is not JSON this API reads.")));
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Where the user opens the sign-in page: the public address set under System > General, else this request's own.</summary>
    private static string PublicBase(HttpContext http, IMonitoringWorkspaceStore store) =>
        store.GetPublicAddress().Configured ?? $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
}
