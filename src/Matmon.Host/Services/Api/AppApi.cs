using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Matmon.Core.Domain;
using Matmon.Probe;

namespace Matmon.Host.Services.Api;

/// <summary>The body of <c>POST /api/app/v1/device/start</c>.</summary>
public sealed record AppDeviceStartRequest(string? Client = null, string? DeviceName = null);

/// <summary>The body of <c>POST /api/app/v1/device/poll</c>.</summary>
public sealed record AppDevicePollRequest(string? DeviceCode = null);

/// <summary>The body of <c>POST /api/app/v1/alerts/{id}/ack</c>.</summary>
public sealed record AppAcknowledgeRequest(string? Note = null);

/// <summary>The body of <c>POST /api/app/v1/alerts/{id}/mute</c>: minutes (null or 0 = until un-muted).</summary>
public sealed record AppMuteRequest(int? Minutes = null);

/// <summary>The body of <c>POST /api/app/v1/push</c> (and of <c>DELETE</c>, which reads only the endpoint): a Web Push
/// subscription - the app's push address at Matmon Cloud's APNs bridge and the keys the message is encrypted for.</summary>
public sealed record AppPushRequest(string? Endpoint = null, string? P256dh = null, string? Auth = null, string? Name = null);

/// <summary>Who calls the app API: an enabled user, and the app (null when the call came through the cloud tunnel).</summary>
public sealed record AppCaller(MatmonUser User, AppDevice? Device);

/// <summary>
/// The app API of the instance (<c>/api/app/v1</c>, Primary only) for the native apps (MatmonMobile): device sign-in, the
/// signed-in user, an overview, the alerts, the tree, a sensor with its history, and - with the right role, by the same rules
/// as the web UI - acknowledging an alert and starting a check. A call is authenticated by an app token
/// (<c>Authorization: Bearer mma_...</c>, see <see cref="AppDevice"/>) or by having come through the instance's own cloud
/// tunnel with the cloud's trusted identity assertion (Matmon.Cloud's app proxy) - never by a cookie, so a browser page cannot
/// drive it. Kept apart from the endpoint mapping (<see cref="AppApiEndpoints"/>) so it is tested without a web host; every
/// answer is an <see cref="ApiAnswer"/>, errors <c>{ error, message }</c>, times ISO-8601 UTC to the second ("...Z").
/// </summary>
public sealed class AppApi(
    IMonitoringWorkspaceStore store,
    IDashboardSnapshotProvider? dashboard = null,
    Func<IReadOnlyCollection<Guid>, int>? wakeSensors = null)
{
    /// <summary>A history answer has at most this many points (averaged buckets).</summary>
    public const int MaxHistoryPoints = 300;

    /// <summary>Raw checks read for one history answer at most (a week of 30-second checks is ~20 000).</summary>
    private const int MaxHistoryRaw = 50_000;

    // ---- authentication ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The caller of a request: an app token in <paramref name="authorization"/> wins; without one, the principal is accepted
    /// only when <paramref name="trustedTunnel"/> says it was made from the cloud's trusted assertion (never a cookie). A
    /// disabled or deleted user is refused like an unknown token.
    /// </summary>
    public static (ApiAnswer? Refusal, AppCaller? Caller) Authenticate(IMonitoringWorkspaceStore store, string? authorization, bool trustedTunnel, ClaimsPrincipal? principal)
    {
        var secret = AppDeviceSecret.FromAuthorization(authorization);
        if (secret is not null)
        {
            var check = store.CheckAppDeviceToken(secret);
            return check.Result == AppDeviceCheckResult.Ok
                ? (null, new AppCaller(check.User!, check.Device))
                : (InvalidToken(), null);
        }

        if (trustedTunnel && principal is not null && MatmonSecurity.TryGetCurrentUserId(principal, out var userId))
        {
            return store.FindUser(userId) is { IsEnabled: true } user
                ? (null, new AppCaller(user, null))
                : (InvalidToken(), null);
        }

        return (ApiAnswer.Problem(401, "token_required", "Sign in to this instance with the app: Authorization: Bearer mma_..."), null);
    }

    private static ApiAnswer InvalidToken() =>
        ApiAnswer.Problem(401, "invalid_token", "This app is not signed in any more (disconnected, or its user was disabled or removed). Sign in again.");

    // ---- device sign-in ---------------------------------------------------------------------------------------------

    public static ApiAnswer Start(AppDeviceSignIns signIns, AppDeviceStartRequest? request, string publicBase, DateTimeOffset now)
    {
        var started = signIns.Start(request?.Client, request?.DeviceName, now);
        if (started is null)
        {
            return ApiAnswer.Problem(429, "too_many_requests", "Too many sign-ins are waiting - try again in a few minutes.");
        }

        return ApiAnswer.Ok(new
        {
            deviceCode = started.DeviceCode,
            userCode = started.UserCode,
            verificationUrl = $"{publicBase.TrimEnd('/')}/account/apps/link?code={started.UserCode}",
            interval = started.Interval,
            expiresIn = started.ExpiresIn
        });
    }

    public ApiAnswer Poll(AppDeviceSignIns signIns, AppDevicePollRequest? request, DateTimeOffset now)
    {
        var poll = signIns.Poll(request?.DeviceCode, now);
        switch (poll.Status)
        {
            case AppSignInStatus.Pending:
                return ApiAnswer.Problem(428, "authorization_pending", "Waiting for the sign-in to be allowed on the instance.");
            case AppSignInStatus.Denied:
                return ApiAnswer.Problem(400, "access_denied", "The sign-in was refused.");
            case AppSignInStatus.Approved:
                var user = store.FindUser(poll.UserId!.Value);
                if (user is not { IsEnabled: true })
                {
                    return ApiAnswer.Problem(400, "access_denied", "The account that allowed the sign-in is no longer active.");
                }

                AppDeviceIssue issue;
                try
                {
                    issue = store.CreateAppDevice(user.Id, poll.DeviceName, poll.Client);
                }
                catch (InvalidOperationException)
                {
                    return ApiAnswer.Problem(400, "access_denied", "The account that allowed the sign-in is no longer active.");
                }

                return ApiAnswer.Ok(new { token = issue.Secret, accountName = AccountName(user) });
            default:
                return ApiAnswer.Problem(400, "expired_token", "The sign-in expired - start it again.");
        }
    }

    /// <summary>The app disconnects itself: its AppDevice goes.</summary>
    public ApiAnswer Disconnect(AppCaller caller) =>
        caller.Device is { } device && store.RemoveAppDevice(device.Id, caller.User.Id)
            ? ApiAnswer.Ok(new { ok = true })
            : ApiAnswer.Problem(404, "not_found", "This call was not made with an app token, so there is no app to disconnect.");

    // ---- push notifications -----------------------------------------------------------------------------------------

    /// <summary>
    /// The app switches notifications on for its user: its subscription becomes one of the user's <see cref="PushDevice"/>s,
    /// exactly like a browser's, so the rules with the "Browser notifications" sender reach it and Account > Notifications
    /// lists it. The endpoint is the app's address at Matmon Cloud's APNs bridge; the instance encrypts every message for the
    /// app's key, so the bridge forwards what it cannot read. Registering the same endpoint again updates it (the app does so
    /// at each start). <c>reached</c> says whether an enabled rule with that sender reaches the user at all.
    /// </summary>
    public ApiAnswer RegisterPush(MatmonUser user, AppPushRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Endpoint) || string.IsNullOrWhiteSpace(request.P256dh) || string.IsNullOrWhiteSpace(request.Auth))
        {
            return ApiAnswer.Problem(400, "bad_request", "endpoint, p256dh and auth are needed.");
        }

        PushDevice device;
        try
        {
            device = store.RegisterPushDevice(user.Id, request.Endpoint, request.P256dh, request.Auth,
                string.IsNullOrWhiteSpace(request.Name) ? "MatMon app" : request.Name);
        }
        catch (InvalidOperationException exception)
        {
            return ApiAnswer.Problem(400, "bad_request", exception.Message);
        }

        return ApiAnswer.Ok(new { id = device.Id, reached = PushReaches(user) });
    }

    /// <summary>The app switches notifications off again (or disconnects): the user's device with that endpoint goes.</summary>
    public ApiAnswer RemovePush(MatmonUser user, string? endpoint)
    {
        var clean = endpoint?.Trim();
        var device = string.IsNullOrEmpty(clean)
            ? null
            : store.GetPushDevices(user.Id).FirstOrDefault(candidate => string.Equals(candidate.Endpoint, clean, StringComparison.Ordinal));
        return ApiAnswer.Ok(new { ok = true, removed = device is not null && store.RemovePushDevice(device.Id, user.Id) });
    }

    /// <summary>Whether an enabled rule with an enabled browser-notification sender names this user: a built-in user group
    /// their role belongs to, or an enabled receiver with their e-mail address (what <c>CreateBrowserPush</c> resolves).</summary>
    public bool PushReaches(MatmonUser user)
    {
        var workspace = store.Workspace;
        var senders = workspace.NotificationSenders
            .Where(sender => sender.Kind == NotificationEndpointKind.Push && sender.Enabled)
            .Select(sender => sender.Id)
            .ToHashSet();
        var email = user.Email?.Trim() ?? string.Empty;
        return workspace.NotificationRules.Any(rule =>
            rule.Enabled && rule.SenderId is Guid senderId && senders.Contains(senderId) && rule.ReceiverId is Guid receiverId
            && (NotificationReceiverDefaults.Find(receiverId) is { } group
                ? group.RoleMatch(user.Role)
                : email.Length > 0 && workspace.NotificationReceivers.FirstOrDefault(candidate => candidate.Id == receiverId) is { Kind: NotificationEndpointKind.Email, Enabled: true } receiver
                    && receiver.Target.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Contains(email, StringComparer.OrdinalIgnoreCase)));
    }

    // ---- reading ----------------------------------------------------------------------------------------------------

    public static ApiAnswer Me(MatmonUser user) => ApiAnswer.Ok(new
    {
        email = AccountName(user),
        name = string.IsNullOrWhiteSpace(user.Username) ? AccountName(user) : user.Username,
        role = user.Role.ToString().ToLowerInvariant(),
        canAcknowledge = CanAcknowledge(user),
        canMute = CanMute(user),
        canCheck = CanCheck(user)
    });

    public ApiAnswer Status(DateTimeOffset now)
    {
        var snapshot = Snapshot();
        var probes = snapshot.Probes.Where(probe => !probe.IsAgent).ToList();
        return ApiAnswer.Ok(new
        {
            instanceName = snapshot.WorkspaceName,
            version = MatmonVersion.Current,
            generatedUtc = Utc(now),
            alerts = new
            {
                open = snapshot.ActiveAlertCount,
                acknowledged = snapshot.AcknowledgedAlertCount,
                error = snapshot.ErrorAlertCount,
                warning = snapshot.WarningAlertCount
            },
            sensors = new
            {
                total = snapshot.SensorCount,
                ok = snapshot.HealthySensorCount,
                warning = snapshot.WarningSensorCount,
                error = snapshot.ErrorSensorCount,
                acknowledged = snapshot.AcknowledgedSensorCount,
                paused = snapshot.PausedSensorCount,
                unknown = snapshot.OtherSensorCount
            },
            probes = new
            {
                total = probes.Count,
                online = probes.Count(probe => probe.ConnectionStateKey == "ok")
            }
        });
    }

    /// <summary>The active alerts, newest first; with <paramref name="all"/> also those resolved in the last
    /// <paramref name="hours"/> (1..720, default 24) - the alert history; <paramref name="elementId"/> = one element's only.</summary>
    public ApiAnswer Alerts(bool all, DateTimeOffset now, int? hours = null, Guid? elementId = null)
    {
        var since = now.AddHours(-Math.Clamp(hours ?? 24, 1, 720));
        var mutes = Mutes();
        var items = store.Workspace.Alerts
            .Where(alert => elementId is not { } id || alert.ElementId == id)
            .Where(alert => alert.IsActive || all && alert.ResolvedUtc >= since)
            .OrderByDescending(alert => alert.FirstSeenUtc)
            .ThenByDescending(alert => alert.LastSeenUtc)
            .Select(alert => AlertItem(alert, mutes))
            .ToList();
        return ApiAnswer.Ok(new { items });
    }

    /// <summary>The elements whose alerts are muted now (System-wide, as the Alerts page lists them).</summary>
    public ApiAnswer MuteList() => ApiAnswer.Ok(new
    {
        items = store.GetActiveAlertMutes().Select(mute => new
        {
            elementId = mute.ElementId,
            name = mute.ElementName,
            path = string.IsNullOrWhiteSpace(mute.ElementPath) ? mute.ElementName : mute.ElementPath,
            mutedUntilUtc = Utc(mute.MutedUntilUtc),
            mutedBy = mute.MutedBy
        }).ToList()
    });

    /// <summary>
    /// The event log as the web Events page shows it (every signed-in role reads it), newest first: all events or one
    /// element's, <paramref name="limit"/> 1..200 (default 50), and for paging only those before <paramref name="before"/>.
    /// The app's times are whole seconds, so a <paramref name="before"/> without a fraction counts its whole second: a page may
    /// repeat the last event(s) of the previous one (same id) but never skips one that shares its second.
    /// </summary>
    public ApiAnswer Events(int? limit, string? before, Guid? elementId)
    {
        DateTimeOffset? beforeUtc = null;
        if (!string.IsNullOrWhiteSpace(before))
        {
            if (!DateTimeOffset.TryParse(before.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                return ApiAnswer.Problem(400, "bad_request", "before must be an ISO-8601 time, e.g. 2026-12-16T09:30:00Z.");
            }

            beforeUtc = parsed.Ticks % TimeSpan.TicksPerSecond == 0 ? parsed.AddSeconds(1) : parsed;
        }

        var take = Math.Clamp(limit ?? 50, 1, 200);
        var items = store.GetEventsPage(elementId, beforeUtc, take).Select(entry => new
        {
            id = entry.Id,
            timeUtc = Utc(entry.TimestampUtc),
            kind = JsonNamingPolicy.CamelCase.ConvertName(entry.Kind.ToString()),
            elementId = entry.ElementId,
            elementKind = entry.ElementKind?.ToString().ToLowerInvariant(),
            name = entry.ElementName,
            path = string.IsNullOrWhiteSpace(entry.ElementPath) ? entry.ElementName : entry.ElementPath,
            state = entry.State is { } state ? MonitoringStatePresentation.Key(state) : null,
            message = entry.Message,
            actor = string.IsNullOrWhiteSpace(entry.Actor) ? null : entry.Actor
        }).ToList();
        return ApiAnswer.Ok(new { items });
    }

    /// <summary>Every element flat in tree order with the state the web UI's tree shows (a container: its worst child).</summary>
    public ApiAnswer Tree()
    {
        var snapshot = Snapshot();
        var elements = store.GetAllElements().ToDictionary(element => element.Id);
        var latest = store.GetLatestSensorObservations();
        var items = snapshot.Nodes.Select(node =>
        {
            elements.TryGetValue(node.Id, out var element);
            var sensor = element as SensorElement;
            return new
            {
                id = node.Id,
                parentId = element?.ParentId,
                kind = node.Kind.ToString().ToLowerInvariant(),
                name = node.Name,
                state = node.StateKey,
                message = string.IsNullOrWhiteSpace(node.StateMessage) ? null : node.StateMessage,
                paused = sensor?.IsPaused ?? false,
                lastCheckUtc = sensor is not null && latest.TryGetValue(sensor.Id, out var observation) ? Utc(observation.TimestampUtc) : null,
                sensorType = sensor?.SensorTypeKey
            };
        }).ToList();
        return ApiAnswer.Ok(new { items });
    }

    public ApiAnswer Sensor(Guid id, DateTimeOffset now)
    {
        if (store.FindElement(id) is not SensorElement sensor)
        {
            return NotFound("There is no sensor with that id.");
        }

        var byId = store.GetAllElements().ToDictionary(element => element.Id);
        var latest = store.GetLatestObservation(sensor.Id);
        var settings = store.GetSensorExecutionPlan(sensor.Id)?.EffectiveSettings ?? sensor.Settings;
        var (state, message) = StateOf(sensor, latest, settings, now);
        return ApiAnswer.Ok(new
        {
            id = sensor.Id,
            name = sensor.Name,
            path = McpServer.PathOf(sensor, byId),
            sensorType = sensor.SensorTypeKey,
            state,
            message,
            paused = sensor.IsPaused,
            lastCheckUtc = latest is null ? null : Utc(latest.TimestampUtc),
            intervalSeconds = (int)Math.Round(DashboardSnapshotProvider.EffectiveInterval(settings, sensor.SensorTypeKey).TotalSeconds),
            channels = (latest?.Channels ?? []).Where(channel => !channel.IsVirtual).Select(channel => new
            {
                name = string.IsNullOrWhiteSpace(channel.Label) ? channel.Key : channel.Label,
                value = channel.Value is { } value && double.IsFinite(value) ? value : (double?)null,
                text = string.IsNullOrWhiteSpace(channel.Message) ? null : channel.Message,
                unit = string.IsNullOrWhiteSpace(channel.Unit) ? null : channel.Unit,
                state = channel.State is { } channelState
                    ? MonitoringStatePresentation.Key(channelState)
                    : latest!.State == SensorState.Healthy ? "ok" : "unknown"
            }).ToList(),
            alerts = store.GetElementAlerts(sensor.Id).Where(alert => alert.IsActive)
                .OrderByDescending(alert => alert.FirstSeenUtc).Select(alert => AlertItem(alert, Mutes())).ToList()
        });
    }

    /// <summary>The sensor's primary channel over the last <paramref name="hours"/> (1..168, default 24): raw checks, else the
    /// statistics averages; at most <see cref="MaxHistoryPoints"/> points, averaged into equal time buckets.</summary>
    public ApiAnswer History(Guid id, int? hours, DateTimeOffset now)
    {
        if (store.FindElement(id) is not SensorElement sensor)
        {
            return NotFound("There is no sensor with that id.");
        }

        var span = Math.Clamp(hours ?? 24, 1, 168);
        var from = now.AddHours(-span);
        var raw = store.GetSensorObservationsBetween(sensor.Id, from, now, MaxHistoryRaw).OrderBy(observation => observation.TimestampUtc).ToList();
        var measured = raw.LastOrDefault(observation => observation.Channels.Any(channel => !channel.IsVirtual && channel.Value.HasValue))
            ?? store.GetLatestObservation(sensor.Id);
        var (key, label, unit) = MainChannel(measured);

        var points = new List<(DateTimeOffset At, double Value)>();
        if (key is not null)
        {
            // Only a reading a channel really measured: a failed check carries none, and its bare value is its state (0).
            points.AddRange(raw
                .Select(observation => (observation.TimestampUtc, Value: observation.Channels
                    .FirstOrDefault(channel => string.Equals(channel.Key, key, StringComparison.OrdinalIgnoreCase))?.Value))
                .Where(point => point.Value is { } value && double.IsFinite(value))
                .Select(point => (point.TimestampUtc, point.Value!.Value)));

            if (points.Count == 0)
            {
                points.AddRange(store.GetSensorStatistics(sensor.Id, from.AddDays(-1))
                    .Where(bucket => bucket.Average is { } average && double.IsFinite(average)
                        && string.Equals(bucket.DefaultChannelKey, key, StringComparison.OrdinalIgnoreCase))
                    .Select(bucket => (At: bucket.BucketStartUtc.AddMinutes(bucket.BucketMinutes / 2d), Value: bucket.Average!.Value))
                    .Where(point => point.At >= from && point.At <= now)
                    .OrderBy(point => point.At));
            }
        }

        return ApiAnswer.Ok(new
        {
            channel = label,
            unit,
            points = Downsample(points, from, now).Select(point => new { t = Utc(point.At), v = Math.Round(point.Value, 4) }).ToList()
        });
    }

    // ---- acting -----------------------------------------------------------------------------------------------------

    public ApiAnswer Acknowledge(MatmonUser user, Guid alertId, string? note)
    {
        if (!CanAcknowledge(user))
        {
            return Forbidden("Your role may not acknowledge alerts (viewers read only).");
        }

        var alert = store.Workspace.Alerts.FirstOrDefault(candidate => candidate.Id == alertId);
        if (alert is null || !alert.IsActive)
        {
            return NotFound("There is no open alert with that id.");
        }

        return store.AcknowledgeAlert(alertId, $"{AccountName(user)} (app)", note)
            ? ApiAnswer.Ok(new { ok = true })
            : NotFound("There is no open alert with that id.");
    }

    /// <summary>
    /// Mutes the alerts of the alert's element, as the Alerts page's Mute does (operators and admins): the current episode is
    /// resolved and nothing re-opens until the mute ends - after <paramref name="minutes"/> (1..43200), or with null / 0 until
    /// someone un-mutes it (the page's "until un-muted").
    /// </summary>
    public ApiAnswer Mute(MatmonUser user, Guid alertId, int? minutes)
    {
        if (!CanMute(user))
        {
            return Forbidden("Your role may not mute alerts (viewers read only).");
        }

        var alert = store.Workspace.Alerts.FirstOrDefault(candidate => candidate.Id == alertId);
        if (alert is null)
        {
            return NotFound("There is no alert with that id.");
        }

        if (minutes is < 0 or > MaxMuteMinutes)
        {
            return ApiAnswer.Problem(400, "bad_request", $"minutes must be 1..{MaxMuteMinutes} (30 days), or 0 / null to mute until un-muted.");
        }

        store.MuteElementAlerts(alert.ElementId, minutes is > 0 ? TimeSpan.FromMinutes(minutes.Value) : null, $"{AccountName(user)} (app)");
        var mute = store.GetActiveAlertMutes().FirstOrDefault(candidate => candidate.ElementId == alert.ElementId);
        return ApiAnswer.Ok(new { ok = true, mutedUntilUtc = Utc(mute?.MutedUntilUtc) });
    }

    /// <summary>Ends an element's mute (as the Alerts page's Un-mute); an element that was not muted is fine too.</summary>
    public ApiAnswer Unmute(MatmonUser user, Guid elementId)
    {
        if (!CanMute(user))
        {
            return Forbidden("Your role may not un-mute alerts (viewers read only).");
        }

        if (store.FindElement(elementId) is null && store.GetActiveAlertMutes().All(mute => mute.ElementId != elementId))
        {
            return NotFound("There is no element with that id.");
        }

        var unmuted = store.UnmuteElement(elementId, $"{AccountName(user)} (app)");
        return ApiAnswer.Ok(new { ok = true, unmuted });
    }

    /// <summary>The longest mute the app sets in one go (30 days, as the MCP server).</summary>
    public const int MaxMuteMinutes = 43_200;

    public ApiAnswer Check(MatmonUser user, Guid sensorId)
    {
        if (!CanCheck(user))
        {
            return Forbidden("Only administrators may start a check.");
        }

        if (store.FindElement(sensorId) is not SensorElement sensor)
        {
            return NotFound("There is no sensor with that id.");
        }

        // A paused sensor, or one started less than 10 s ago, is not started again: started = false.
        var started = !sensor.IsPaused && wakeSensors is not null && wakeSensors([sensor.Id]) > 0;
        return new ApiAnswer(202, new { ok = true, started });
    }

    // ---- rules shared with the web UI ---------------------------------------------------------------------------------

    /// <summary>As the Alerts page: admins and users (operators) acknowledge, viewers read only (<c>MatmonSecurity.CanOperateAlerts</c>).</summary>
    public static bool CanAcknowledge(MatmonUser user) => user.Role is MatmonUserRole.Admin or MatmonUserRole.User;

    /// <summary>As the Alerts page's Mute / Un-mute - the same POST rule as acknowledging.</summary>
    public static bool CanMute(MatmonUser user) => CanAcknowledge(user);

    /// <summary>As the sensor page's "Run now": a POST there is an admin's (<c>MatmonPageWriteGuard</c>).</summary>
    public static bool CanCheck(MatmonUser user) => user.Role == MatmonUserRole.Admin;

    public static string AccountName(MatmonUser user) => string.IsNullOrWhiteSpace(user.Email) ? user.Username : user.Email.Trim();

    /// <summary>ISO-8601 UTC to the second ("2026-12-16T09:30:00Z") - what Swift's <c>.iso8601</c> date strategy reads.</summary>
    public static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string? Utc(DateTimeOffset? value) => value is { } at ? Utc(at) : null;

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private DashboardSnapshot Snapshot() =>
        (dashboard ?? throw new InvalidOperationException("The app API needs the dashboard snapshot provider.")).CreateSnapshot();

    private Dictionary<Guid, AlertMuteInfo> Mutes() =>
        store.GetActiveAlertMutes().GroupBy(mute => mute.ElementId).ToDictionary(group => group.Key, group => group.First());

    private static object AlertItem(MonitoringAlert alert, IReadOnlyDictionary<Guid, AlertMuteInfo> mutes) => new
    {
        id = alert.Id,
        elementId = alert.ElementId,
        elementKind = alert.ElementKind.ToString().ToLowerInvariant(),
        name = alert.ElementName,
        path = string.IsNullOrWhiteSpace(alert.ElementPath) ? alert.ElementName : alert.ElementPath,
        state = MonitoringStatePresentation.Key(alert.State),
        message = alert.Message,
        firstSeenUtc = Utc(alert.FirstSeenUtc),
        lastSeenUtc = Utc(alert.LastSeenUtc),
        acknowledgedUtc = Utc(alert.AcknowledgedUtc),
        acknowledgedBy = alert.AcknowledgedBy,
        recoveredUtc = Utc(alert.RecoveredUtc),
        resolvedUtc = Utc(alert.ResolvedUtc),
        muted = mutes.ContainsKey(alert.ElementId),
        mutedUntilUtc = mutes.TryGetValue(alert.ElementId, out var mute) ? Utc(mute.MutedUntilUtc) : null
    };

    /// <summary>A sensor's state as its page and the tree show it: paused, no result yet = unknown, an overdue result = unknown.</summary>
    private static (string State, string Message) StateOf(SensorElement sensor, SensorObservation? latest, MonitoringSettings settings, DateTimeOffset now)
    {
        if (sensor.IsPaused)
        {
            return (MonitoringStatePresentation.PausedKey, "sensor paused");
        }

        if (latest is null)
        {
            return (MonitoringStatePresentation.UnknownKey, "no measurements yet");
        }

        if (now - latest.TimestampUtc > DashboardSnapshotProvider.EffectiveStaleAfter(settings, sensor.SensorTypeKey))
        {
            return (MonitoringStatePresentation.UnknownKey, "awaiting refresh (overdue)");
        }

        return (MonitoringStatePresentation.Key(latest.State), latest.Message ?? string.Empty);
    }

    /// <summary>The channel a chart of this sensor shows: the observation's default channel, else the one marked default, else
    /// the first that measured something (never a virtual one). Same choice as the reports.</summary>
    private static (string? Key, string Label, string? Unit) MainChannel(SensorObservation? observation)
    {
        if (observation?.Channels is not { Count: > 0 } channels)
        {
            return (null, "Value", null);
        }

        var chosen = channels.FirstOrDefault(channel => !channel.IsVirtual && channel.Value.HasValue
                         && string.Equals(channel.Key, observation.DefaultChannelKey, StringComparison.OrdinalIgnoreCase))
                     ?? channels.FirstOrDefault(channel => channel.IsDefault && !channel.IsVirtual && channel.Value.HasValue)
                     ?? channels.FirstOrDefault(channel => !channel.IsVirtual && channel.Value.HasValue);
        return chosen is null
            ? (null, "Value", null)
            : (chosen.Key, string.IsNullOrWhiteSpace(chosen.Label) ? chosen.Key : chosen.Label, string.IsNullOrWhiteSpace(chosen.Unit) ? null : chosen.Unit);
    }

    /// <summary>At most <see cref="MaxHistoryPoints"/> points: the window cut into equal slices, each non-empty slice one point
    /// (mean time, mean value). Fewer points than that are returned as they are.</summary>
    public static IReadOnlyList<(DateTimeOffset At, double Value)> Downsample(IReadOnlyList<(DateTimeOffset At, double Value)> points, DateTimeOffset from, DateTimeOffset to)
    {
        if (points.Count <= MaxHistoryPoints)
        {
            return points;
        }

        var sliceTicks = Math.Max(1, (to - from).Ticks / MaxHistoryPoints);
        return points
            .GroupBy(point => Math.Clamp((point.At - from).Ticks / sliceTicks, 0, MaxHistoryPoints - 1))
            .OrderBy(group => group.Key)
            .Select(group => (new DateTimeOffset((long)group.Average(point => (double)point.At.UtcTicks), TimeSpan.Zero), group.Average(point => point.Value)))
            .ToList();
    }

    private static ApiAnswer NotFound(string message) => ApiAnswer.Problem(404, "not_found", message);

    private static ApiAnswer Forbidden(string message) => ApiAnswer.Problem(403, "forbidden", message);
}
