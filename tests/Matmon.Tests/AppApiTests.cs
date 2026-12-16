using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Matmon.Core.Domain;
using Matmon.Core.Telemetry;
using Matmon.Host.Services;
using Matmon.Host.Services.Api;
using Matmon.Host.Services.WebPush;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matmon.Tests;

/// <summary>
/// The app API for the native apps (<c>/api/app/v1</c>): device sign-in (start, pending, allowed, denied, expired), the app
/// token (hashed, refused once its user is disabled or deleted, never in a backup, gone with its user), the tunnel principal
/// accepted only when trusted, and the reading and acting calls with the web UI's role rules.
/// </summary>
public sealed class AppApiTests : IDisposable
{
    private static readonly Guid RootId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid HostId = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid SensorId = new("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Admin = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Operator = new("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid Viewer = new("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid Disabled = new("aaaaaaaa-0000-0000-0000-000000000004");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "matmon-appapi-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];
    private SqliteTelemetryRepository? _telemetry;

    public AppApiTests() => Directory.CreateDirectory(_dir);

    /// <summary>A store with extra top-level members (for <see cref="AppApiPushTests"/>).</summary>
    internal InMemoryMonitoringWorkspaceStore BootFor(string extra) => Boot(extra);

    public void Dispose()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            owned.Dispose();
        }
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private InMemoryMonitoringWorkspaceStore Boot(string extra = "")
    {
        var path = Path.Combine(_dir, $"ws-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": {{InMemoryMonitoringWorkspaceStore.CurrentSchemaVersion}},
              "setupCompletedUtc": "2026-10-01T00:00:00Z",
              "users": [
                { "id": "{{Admin}}", "username": "admin", "email": "admin@example.com", "role": "Admin", "isEnabled": true, "passwordHash": "x" },
                { "id": "{{Operator}}", "username": "operator", "email": "operator@example.com", "role": "User", "isEnabled": true, "passwordHash": "x" },
                { "id": "{{Viewer}}", "username": "viewer", "email": "viewer@example.com", "role": "Viewer", "isEnabled": true, "passwordHash": "x" },
                { "id": "{{Disabled}}", "username": "gone", "email": "gone@example.com", "role": "Admin", "isEnabled": false, "passwordHash": "x" }
              ],{{extra}}
              "rootProbe": { "$kind": "probe", "probeId": "primary", "id": "{{RootId}}", "name": "Primary Probe", "children": [
                { "$kind": "host", "id": "{{HostId}}", "parentId": "{{RootId}}", "name": "web-01", "address": "10.0.0.10", "children": [
                  { "$kind": "sensor", "id": "{{SensorId}}", "parentId": "{{HostId}}", "name": "HTTP", "sensorTypeKey": "http", "target": "https://web-01" }
                ] }
              ] }
            }
            """);
        var telemetry = new SqliteTelemetryRepository(Path.Combine(_dir, $"t-{Guid.NewGuid():N}.db"));
        var store = new InMemoryMonitoringWorkspaceStore(
            new AppApiTestEnvironment(_dir), new MatmonRuntimeOptions { WorkspacePath = path }, new MatmonAuthOptions(),
            new EphemeralDataProtectionProvider(), telemetry, NullLogger<InMemoryMonitoringWorkspaceStore>.Instance);
        _telemetry = telemetry;
        _owned.Add(telemetry);
        _owned.Add(store);
        return store;
    }

    private static DashboardSnapshotProvider Dashboard(IMonitoringWorkspaceStore store)
    {
        var options = new MatmonRuntimeOptions();
        return new DashboardSnapshotProvider(store, new InMemoryProbeRegistry(options), options);
    }

    private static JsonElement Read(ApiAnswer answer) =>
        JsonSerializer.SerializeToElement(answer.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string Error(ApiAnswer answer) => Read(answer).GetProperty("error").GetString()!;

    private static MatmonUser User(IMonitoringWorkspaceStore store, Guid id) => store.FindUser(id)!;

    private static SensorExecutionResult Latency(SensorState state, double milliseconds, string message) =>
        new(state, TimeSpan.FromMilliseconds(5), milliseconds, message)
        {
            DefaultChannelKey = "latency",
            Channels =
            [
                new SensorChannelValue { Key = "latency", Label = "Latency", Value = milliseconds, Unit = "ms", IsDefault = true, State = state },
                new SensorChannelValue { Key = "sensorState", Label = "State", Value = state == SensorState.Healthy ? 1 : 0, IsVirtual = true }
            ]
        };

    // ---- device sign-in ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_sign_in_waits_until_it_is_allowed_and_then_hands_out_a_token_once()
    {
        var store = Boot();
        var signIns = new AppDeviceSignIns();
        var api = new AppApi(store);
        var now = DateTimeOffset.UtcNow;

        var start = Read(AppApi.Start(signIns, new AppDeviceStartRequest("matmon-ios", "iPhone von Matthias"), "https://monitor.example.com/", now));
        var deviceCode = start.GetProperty("deviceCode").GetString()!;
        var userCode = start.GetProperty("userCode").GetString()!;
        Assert.Matches("^[B-Z]{4}-[B-Z]{4}$", userCode);
        Assert.Equal($"https://monitor.example.com/account/apps/link?code={userCode}", start.GetProperty("verificationUrl").GetString());
        Assert.Equal(3, start.GetProperty("interval").GetInt32());
        Assert.Equal(600, start.GetProperty("expiresIn").GetInt32());

        var pending = api.Poll(signIns, new AppDevicePollRequest(deviceCode), now);
        Assert.Equal(428, pending.Status);
        Assert.Equal("authorization_pending", Error(pending));

        // the page finds it by the code however it is typed, and the user allows it
        var request = signIns.Find(userCode.Replace("-", string.Empty).ToLowerInvariant(), now);
        Assert.Equal("iPhone von Matthias", request!.DeviceName);
        Assert.True(signIns.Approve(userCode, Operator, now));
        Assert.Null(signIns.Find(userCode, now)); // decided: the page no longer offers it

        var granted = api.Poll(signIns, new AppDevicePollRequest(deviceCode), now);
        Assert.Equal(200, granted.Status);
        var token = Read(granted).GetProperty("token").GetString()!;
        Assert.StartsWith("mma_", token);
        Assert.Equal(47, token.Length); // mma_ + 32 bytes base64url
        Assert.Equal("operator@example.com", Read(granted).GetProperty("accountName").GetString());

        var device = Assert.Single(store.GetAppDevices(Operator));
        Assert.Equal("iPhone von Matthias", device.Name);
        Assert.Equal("matmon-ios", device.Client);
        Assert.Equal(AppDeviceSecret.Hash(token), device.TokenHash);

        // answered once: a second poll with the same code is an expired one
        Assert.Equal("expired_token", Error(api.Poll(signIns, new AppDevicePollRequest(deviceCode), now)));
    }

    [Fact]
    public void A_denied_an_expired_and_an_unknown_sign_in_say_so()
    {
        var store = Boot();
        var signIns = new AppDeviceSignIns();
        var api = new AppApi(store);
        var now = DateTimeOffset.UtcNow;

        var denied = signIns.Start("matmon-ios", "iPad", now)!;
        Assert.True(signIns.Deny(denied.UserCode, now));
        var answer = api.Poll(signIns, new AppDevicePollRequest(denied.DeviceCode), now);
        Assert.Equal(400, answer.Status);
        Assert.Equal("access_denied", Error(answer));

        var expired = signIns.Start("matmon-ios", "iPad", now)!;
        Assert.False(signIns.Approve(expired.UserCode, Admin, now.AddMinutes(11))); // too late to allow
        Assert.Null(signIns.Find(expired.UserCode, now.AddMinutes(11)));
        var late = api.Poll(signIns, new AppDevicePollRequest(expired.DeviceCode), now.AddMinutes(11));
        Assert.Equal(400, late.Status);
        Assert.Equal("expired_token", Error(late));

        Assert.Equal("expired_token", Error(api.Poll(signIns, new AppDevicePollRequest("nope"), now)));
        Assert.Equal("expired_token", Error(api.Poll(signIns, null, now)));
        Assert.Empty(store.GetAppDevices(Admin));

        // a user disabled between "Allow" and the poll gets no token
        var raced = signIns.Start("matmon-ios", "iPhone", now)!;
        Assert.True(signIns.Approve(raced.UserCode, Disabled, now));
        Assert.Equal("access_denied", Error(api.Poll(signIns, new AppDevicePollRequest(raced.DeviceCode), now)));
    }

    [Theory]
    [InlineData("bcdf-ghjk", "BCDF-GHJK")]
    [InlineData("BCDFGHJK", "BCDF-GHJK")]
    [InlineData(" bcdf ghjk ", "BCDF-GHJK")]
    [InlineData("ABCD-EFGH", null)] // vowels are never in a code
    [InlineData("BCD-FGH", null)]
    [InlineData(null, null)]
    public void A_user_code_is_read_however_it_was_typed(string? typed, string? expected) =>
        Assert.Equal(expected, AppDeviceSignIns.NormalizeUserCode(typed));

    // ---- authentication ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_token_works_until_its_app_is_disconnected_or_its_user_disabled()
    {
        var store = Boot();
        var issue = store.CreateAppDevice(Viewer, "iPhone", "matmon-ios");

        var (refusal, caller) = AppApi.Authenticate(store, "Bearer " + issue.Secret, trustedTunnel: false, principal: null);
        Assert.Null(refusal);
        Assert.Equal(Viewer, caller!.User.Id);
        Assert.Equal(issue.Device.Id, caller.Device!.Id);
        Assert.NotNull(Assert.Single(store.GetAppDevices(Viewer)).LastUsedUtc);

        Assert.Equal("token_required", Error(AppApi.Authenticate(store, null, false, null).Refusal!));
        Assert.Equal(401, AppApi.Authenticate(store, null, false, null).Refusal!.Status);
        Assert.Equal("invalid_token", Error(AppApi.Authenticate(store, "Bearer mma_wrong", false, null).Refusal!));
        Assert.Equal("invalid_token", Error(AppApi.Authenticate(store, "Bearer mmt_an-api-token", false, null).Refusal!));

        // the user is switched off: the same token is refused
        var viewer = User(store, Viewer);
        Assert.True(store.UpdateUser(Viewer, viewer.Username, viewer.Role, isEnabled: false, password: null));
        Assert.Equal("invalid_token", Error(AppApi.Authenticate(store, "Bearer " + issue.Secret, false, null).Refusal!));
        Assert.True(store.UpdateUser(Viewer, viewer.Username, viewer.Role, isEnabled: true, password: null));

        // the app disconnects itself
        var (_, again) = AppApi.Authenticate(store, "Bearer " + issue.Secret, false, null);
        Assert.Equal(200, new AppApi(store).Disconnect(again!).Status);
        Assert.Empty(store.GetAppDevices(Viewer));
        Assert.Equal("invalid_token", Error(AppApi.Authenticate(store, "Bearer " + issue.Secret, false, null).Refusal!));
    }

    [Fact]
    public void The_tunnel_principal_counts_only_when_the_assertion_was_trusted_never_as_a_cookie()
    {
        var store = Boot();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Admin.ToString())], "Cookies"));

        // the same signed-in principal from a cookie: not enough
        Assert.Equal("token_required", Error(AppApi.Authenticate(store, null, trustedTunnel: false, principal).Refusal!));

        var (refusal, caller) = AppApi.Authenticate(store, null, trustedTunnel: true, principal);
        Assert.Null(refusal);
        Assert.Equal(Admin, caller!.User.Id);
        Assert.Null(caller.Device);
        Assert.Equal("not_found", Error(new AppApi(store).Disconnect(caller))); // no app to disconnect

        var disabled = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Disabled.ToString())], "Cookies"));
        Assert.Equal("invalid_token", Error(AppApi.Authenticate(store, null, true, disabled).Refusal!));
    }

    [Fact]
    public void Apps_never_ride_a_backup_go_with_their_user_and_keep_only_a_hash()
    {
        var store = Boot();
        var issue = store.CreateAppDevice(Operator, "iPhone", "matmon-ios");
        var package = Encoding.UTF8.GetString(store.CreateBackupBytes(WorkspaceBackupSection.All));
        Assert.DoesNotContain(issue.Device.TokenHash, package);
        Assert.DoesNotContain(issue.Secret, package);
        Assert.DoesNotContain("matmon-ios", package);

        Assert.True(store.DeleteUser(Operator));
        Assert.Equal(0, store.CountAppDevices());
        Assert.Throws<InvalidOperationException>(() => store.CreateAppDevice(Disabled, "x", "y"));

        Assert.True(InMemoryMonitoringWorkspaceStore.BackupCoverage.ContainsKey("AppDevices"));
    }

    [Fact]
    public void Me_says_the_role_and_what_it_may_do_as_the_web_UI_does()
    {
        var store = Boot();
        var admin = Read(AppApi.Me(User(store, Admin)));
        Assert.Equal("admin@example.com", admin.GetProperty("email").GetString());
        Assert.Equal("admin", admin.GetProperty("name").GetString());
        Assert.Equal("admin", admin.GetProperty("role").GetString());
        Assert.True(admin.GetProperty("canAcknowledge").GetBoolean());
        Assert.True(admin.GetProperty("canCheck").GetBoolean());
        Assert.True(admin.GetProperty("canMute").GetBoolean());

        var op = Read(AppApi.Me(User(store, Operator)));
        Assert.Equal("user", op.GetProperty("role").GetString());
        Assert.True(op.GetProperty("canAcknowledge").GetBoolean());
        Assert.False(op.GetProperty("canCheck").GetBoolean());
        Assert.True(op.GetProperty("canMute").GetBoolean());

        var viewer = Read(AppApi.Me(User(store, Viewer)));
        Assert.Equal("viewer", viewer.GetProperty("role").GetString());
        Assert.False(viewer.GetProperty("canAcknowledge").GetBoolean());
        Assert.False(viewer.GetProperty("canCheck").GetBoolean());
        Assert.False(viewer.GetProperty("canMute").GetBoolean());
    }

    // ---- reading and acting -------------------------------------------------------------------------------------------

    [Fact]
    public void Status_tree_and_alerts_show_a_failing_sensor_and_only_an_operator_acknowledges_it()
    {
        var store = Boot();
        var now = DateTimeOffset.UtcNow;
        store.RecordSensorObservation(SensorId, Latency(SensorState.Critical, 900, "Too slow"), now);
        var api = new AppApi(store, Dashboard(store));

        var status = Read(api.Status(now));
        Assert.Equal("Primary Probe", status.GetProperty("instanceName").GetString());
        Assert.EndsWith("Z", status.GetProperty("generatedUtc").GetString());
        Assert.Equal(1, status.GetProperty("sensors").GetProperty("total").GetInt32());
        Assert.Equal(1, status.GetProperty("sensors").GetProperty("error").GetInt32());
        Assert.Equal(1, status.GetProperty("alerts").GetProperty("open").GetInt32());
        Assert.Equal(1, status.GetProperty("alerts").GetProperty("error").GetInt32());
        Assert.Equal(1, status.GetProperty("probes").GetProperty("total").GetInt32());
        Assert.Equal(1, status.GetProperty("probes").GetProperty("online").GetInt32());

        var tree = Read(api.Tree()).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([RootId, HostId, SensorId], tree.Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, tree[0].GetProperty("parentId").ValueKind);
        Assert.Equal(HostId, tree[2].GetProperty("parentId").GetGuid());
        Assert.Equal(["probe", "host", "sensor"], tree.Select(item => item.GetProperty("kind").GetString()));
        Assert.All(tree, item => Assert.Equal("error", item.GetProperty("state").GetString())); // a container = its worst child
        Assert.Equal("http", tree[2].GetProperty("sensorType").GetString());
        Assert.NotEqual(JsonValueKind.Null, tree[2].GetProperty("lastCheckUtc").ValueKind);

        var alert = Assert.Single(Read(api.Alerts(all: false, now)).GetProperty("items").EnumerateArray());
        var alertId = alert.GetProperty("id").GetGuid();
        Assert.Equal(SensorId, alert.GetProperty("elementId").GetGuid());
        Assert.Equal("sensor", alert.GetProperty("elementKind").GetString());
        Assert.Equal("Primary Probe / web-01 / HTTP", alert.GetProperty("path").GetString());
        Assert.Equal("error", alert.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, alert.GetProperty("acknowledgedUtc").ValueKind);

        // a viewer may not, an unknown alert is a 404, an operator may - recorded as "<e-mail> (app)" with the note
        var refused = api.Acknowledge(User(store, Viewer), alertId, null);
        Assert.Equal(403, refused.Status);
        Assert.Equal("forbidden", Error(refused));
        Assert.Equal("not_found", Error(api.Acknowledge(User(store, Operator), Guid.NewGuid(), null)));
        Assert.Equal(200, api.Acknowledge(User(store, Operator), alertId, "looking into it").Status);

        var acknowledged = Assert.Single(Read(api.Alerts(all: false, now)).GetProperty("items").EnumerateArray());
        Assert.Equal("operator@example.com (app)", acknowledged.GetProperty("acknowledgedBy").GetString());
        Assert.Contains(store.GetElementEvents(SensorId), entry => entry.Message?.Contains("looking into it", StringComparison.Ordinal) == true);
        Assert.Equal(1, Read(api.Status(now)).GetProperty("alerts").GetProperty("acknowledged").GetInt32());

        // recovered + acknowledged = resolved: gone from the active list, still there with all=true
        store.RecordSensorObservation(SensorId, Latency(SensorState.Healthy, 40, "OK"), now.AddSeconds(30));
        Dashboard(store).CreateSnapshot();
        Assert.Empty(Read(api.Alerts(all: false, now.AddMinutes(1))).GetProperty("items").EnumerateArray());
        var resolved = Assert.Single(Read(api.Alerts(all: true, now.AddMinutes(1))).GetProperty("items").EnumerateArray());
        Assert.NotEqual(JsonValueKind.Null, resolved.GetProperty("resolvedUtc").ValueKind);
    }

    [Fact]
    public void A_sensor_shows_its_channels_and_alerts_and_its_history_is_its_main_channel()
    {
        var store = Boot();
        var now = DateTimeOffset.UtcNow;
        for (var minute = 120; minute >= 1; minute--)
        {
            store.RecordSensorObservation(SensorId, Latency(SensorState.Healthy, 100 + minute, "OK"), now.AddMinutes(-minute));
        }
        store.RecordSensorObservation(SensorId, new SensorExecutionResult(SensorState.Critical, TimeSpan.FromSeconds(10), 0, "Timed out"), now);
        var api = new AppApi(store, Dashboard(store));

        var sensor = Read(api.Sensor(SensorId, now));
        Assert.Equal("HTTP", sensor.GetProperty("name").GetString());
        Assert.Equal("Primary Probe / web-01 / HTTP", sensor.GetProperty("path").GetString());
        Assert.Equal("http", sensor.GetProperty("sensorType").GetString());
        Assert.Equal("error", sensor.GetProperty("state").GetString());
        Assert.Equal("Timed out", sensor.GetProperty("message").GetString());
        Assert.False(sensor.GetProperty("paused").GetBoolean());
        Assert.True(sensor.GetProperty("intervalSeconds").GetInt32() > 0);
        Assert.Empty(sensor.GetProperty("channels").EnumerateArray()); // the failed check measured nothing

        var history = Read(api.History(SensorId, 24, now));
        Assert.Equal("Latency", history.GetProperty("channel").GetString());
        Assert.Equal("ms", history.GetProperty("unit").GetString());
        var points = history.GetProperty("points").EnumerateArray().ToList();
        Assert.Equal(120, points.Count); // the failed check is no 0 on the chart
        Assert.Equal(220, points[0].GetProperty("v").GetDouble());
        Assert.EndsWith("Z", points[0].GetProperty("t").GetString());

        Assert.Single(Read(api.History(SensorId, 1, now)).GetProperty("points").EnumerateArray(), point => point.GetProperty("v").GetDouble() < 102); // last hour only
        Assert.Equal("not_found", Error(api.Sensor(Guid.NewGuid(), now)));
        Assert.Equal("not_found", Error(api.History(HostId, 24, now))); // a host is no sensor

        // with a measuring result the channels are there, the virtual state channel is not
        store.RecordSensorObservation(SensorId, Latency(SensorState.Warning, 700, "Slow"), now.AddSeconds(5));
        var channel = Assert.Single(Read(api.Sensor(SensorId, now.AddSeconds(5))).GetProperty("channels").EnumerateArray());
        Assert.Equal("Latency", channel.GetProperty("name").GetString());
        Assert.Equal(700, channel.GetProperty("value").GetDouble());
        Assert.Equal("ms", channel.GetProperty("unit").GetString());
        Assert.Equal("warning", channel.GetProperty("state").GetString());
    }

    [Fact]
    public void Events_come_newest_first_per_element_and_page_backwards_without_skipping()
    {
        var store = Boot();
        var start = new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);
        store.RecordSensorObservation(SensorId, Latency(SensorState.Critical, 900, "Too slow"), start);
        var api = new AppApi(store, Dashboard(store));
        var alertId = Assert.Single(store.Workspace.Alerts).Id;
        Assert.Equal(200, api.Acknowledge(User(store, Operator), alertId, "on it").Status);

        var all = Read(api.Events(null, null, null)).GetProperty("items").EnumerateArray().ToList();
        Assert.NotEmpty(all);
        var times = all.Select(item => DateTimeOffset.Parse(item.GetProperty("timeUtc").GetString()!, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(times.OrderByDescending(time => time), times); // newest first

        var ack = all.First(item => item.GetProperty("kind").GetString() == "alertAcknowledged");
        Assert.Equal(SensorId, ack.GetProperty("elementId").GetGuid());
        Assert.Equal("sensor", ack.GetProperty("elementKind").GetString());
        Assert.Equal("HTTP", ack.GetProperty("name").GetString());
        Assert.Equal("Primary Probe / web-01 / HTTP", ack.GetProperty("path").GetString());
        Assert.Equal("error", ack.GetProperty("state").GetString());
        Assert.Equal("operator@example.com (app)", ack.GetProperty("actor").GetString());
        Assert.Contains("on it", ack.GetProperty("message").GetString());
        Assert.Contains(all, item => item.GetProperty("kind").GetString() == "alertRaised");

        // one element's events only; an element without events has none
        Assert.All(Read(api.Events(200, null, SensorId)).GetProperty("items").EnumerateArray(),
            item => Assert.Equal(SensorId, item.GetProperty("elementId").GetGuid()));
        Assert.Empty(Read(api.Events(null, null, Guid.NewGuid())).GetProperty("items").EnumerateArray());

        // limit 1..200
        Assert.Single(Read(api.Events(0, null, null)).GetProperty("items").EnumerateArray());
        Assert.Single(Read(api.Events(1, null, null)).GetProperty("items").EnumerateArray());

        // paging (long ago, before anything else): three events in one second, then an older one - "before" never skips one that
        // shares its second
        var past = new DateTimeOffset(2020, 1, 1, 12, 0, 0, TimeSpan.Zero);
        foreach (var (offset, text) in new[] { (0, "a"), (300, "b"), (700, "c") })
        {
            _telemetry!.AppendEvent(new MonitoringEvent { TimestampUtc = past.AddMilliseconds(offset), Kind = MonitoringEventKind.Info, ElementName = "x", Message = text });
        }
        _telemetry!.AppendEvent(new MonitoringEvent { TimestampUtc = past.AddHours(-1), Kind = MonitoringEventKind.Info, ElementName = "x", Message = "older" });
        var page = Read(api.Events(1, AppApi.Utc(past.AddMinutes(30)), null)).GetProperty("items").EnumerateArray().Single();
        Assert.Equal("c", page.GetProperty("message").GetString());
        Assert.Equal("info", page.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("elementId").ValueKind);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("state").ValueKind);
        var next = Read(api.Events(10, page.GetProperty("timeUtc").GetString(), null)).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("message").GetString()).ToList();
        Assert.Equal(["c", "b", "a", "older"], next); // "c" again (same second), nothing lost
        var exact = Read(api.Events(10, "2020-01-01T12:00:00.500Z", null)).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("message").GetString()).ToList();
        Assert.Equal(["b", "a", "older"], exact); // with a fraction it is strictly before
        Assert.Equal("bad_request", Error(api.Events(null, "yesterday", null)));
    }

    [Fact]
    public void An_operator_mutes_an_alert_for_a_while_or_for_good_and_unmutes_it_and_the_history_reaches_back()
    {
        var store = Boot();
        var now = DateTimeOffset.UtcNow;
        store.RecordSensorObservation(SensorId, Latency(SensorState.Critical, 900, "Too slow"), now);
        var api = new AppApi(store, Dashboard(store));
        var alertId = Assert.Single(store.Workspace.Alerts).Id;

        Assert.Equal("forbidden", Error(api.Mute(User(store, Viewer), alertId, 60)));
        Assert.Equal("not_found", Error(api.Mute(User(store, Operator), Guid.NewGuid(), 60)));
        Assert.Equal("bad_request", Error(api.Mute(User(store, Operator), alertId, 43_201)));
        Assert.Equal("bad_request", Error(api.Mute(User(store, Operator), alertId, -1)));

        // for an hour: the episode leaves the active list, the history shows it muted until then
        var muted = Read(api.Mute(User(store, Operator), alertId, 60));
        Assert.True(muted.GetProperty("ok").GetBoolean());
        var until = DateTimeOffset.Parse(muted.GetProperty("mutedUntilUtc").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(until, now.AddMinutes(59), now.AddMinutes(61));
        Assert.Empty(Read(api.Alerts(false, DateTimeOffset.UtcNow)).GetProperty("items").EnumerateArray());
        var history = Assert.Single(Read(api.Alerts(true, DateTimeOffset.UtcNow)).GetProperty("items").EnumerateArray());
        Assert.True(history.GetProperty("muted").GetBoolean());
        Assert.Equal(muted.GetProperty("mutedUntilUtc").GetString(), history.GetProperty("mutedUntilUtc").GetString());

        var mute = Assert.Single(Read(api.MuteList()).GetProperty("items").EnumerateArray());
        Assert.Equal(SensorId, mute.GetProperty("elementId").GetGuid());
        Assert.Equal("HTTP", mute.GetProperty("name").GetString());
        Assert.Equal("Primary Probe / web-01 / HTTP", mute.GetProperty("path").GetString());
        Assert.Equal("operator@example.com (app)", mute.GetProperty("mutedBy").GetString());

        // for good: no end
        var forever = Read(api.Mute(User(store, Admin), alertId, null));
        Assert.Equal(JsonValueKind.Null, forever.GetProperty("mutedUntilUtc").ValueKind);
        var permanent = Assert.Single(Read(api.MuteList()).GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, permanent.GetProperty("mutedUntilUtc").ValueKind);
        Assert.True(Assert.Single(Read(api.Alerts(true, DateTimeOffset.UtcNow)).GetProperty("items").EnumerateArray()).GetProperty("muted").GetBoolean());

        // un-mute: viewers may not, an unknown element is a 404, twice is fine
        Assert.Equal("forbidden", Error(api.Unmute(User(store, Viewer), SensorId)));
        Assert.Equal("not_found", Error(api.Unmute(User(store, Operator), Guid.NewGuid())));
        Assert.True(Read(api.Unmute(User(store, Operator), SensorId)).GetProperty("unmuted").GetBoolean());
        Assert.False(Read(api.Unmute(User(store, Operator), SensorId)).GetProperty("unmuted").GetBoolean());
        Assert.Empty(Read(api.MuteList()).GetProperty("items").EnumerateArray());
        Assert.False(Assert.Single(Read(api.Alerts(true, DateTimeOffset.UtcNow)).GetProperty("items").EnumerateArray()).GetProperty("muted").GetBoolean());
        Assert.Contains(store.GetElementEvents(SensorId), entry => entry.Kind == MonitoringEventKind.AlertMuted && entry.Actor == "operator@example.com (app)");

        // the history: hours reaches further back (a resolved alert of 3 days ago), elementId narrows to one element
        var later = DateTimeOffset.UtcNow.AddDays(3);
        Assert.Empty(Read(api.Alerts(true, later)).GetProperty("items").EnumerateArray());
        Assert.Single(Read(api.Alerts(true, later, hours: 96)).GetProperty("items").EnumerateArray());
        Assert.Single(Read(api.Alerts(true, later, hours: 96, elementId: SensorId)).GetProperty("items").EnumerateArray());
        Assert.Empty(Read(api.Alerts(true, later, hours: 96, elementId: HostId)).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public void A_long_history_is_averaged_into_at_most_300_points()
    {
        var from = DateTimeOffset.UtcNow.AddHours(-24);
        var points = Enumerable.Range(0, 2880).Select(index => (from.AddSeconds(30 * index), (double)index)).ToList();
        var reduced = AppApi.Downsample(points, from, from.AddHours(24));
        Assert.InRange(reduced.Count, 250, AppApi.MaxHistoryPoints);
        Assert.True(reduced.Zip(reduced.Skip(1)).All(pair => pair.First.At < pair.Second.At));
        Assert.InRange(reduced[0].Value, 0, 10);
        Assert.Equal(10, AppApi.Downsample(points.Take(10).ToList(), from, from.AddHours(24)).Count);
    }

    [Fact]
    public void Only_an_admin_starts_a_check_and_a_paused_sensor_is_not_started()
    {
        var store = Boot();
        var woken = new List<Guid>();
        var api = new AppApi(store, null, ids => { woken.AddRange(ids); return ids.Count; });

        Assert.Equal("forbidden", Error(api.Check(User(store, Operator), SensorId)));
        Assert.Equal("forbidden", Error(api.Check(User(store, Viewer), SensorId)));
        Assert.Equal("not_found", Error(api.Check(User(store, Admin), HostId)));

        var started = api.Check(User(store, Admin), SensorId);
        Assert.Equal(202, started.Status);
        Assert.True(Read(started).GetProperty("ok").GetBoolean());
        Assert.True(Read(started).GetProperty("started").GetBoolean());
        Assert.Equal([SensorId], woken);

        store.UpdateElement(SensorId, element => ((SensorElement)element).IsPaused = true);
        var paused = api.Check(User(store, Admin), SensorId);
        Assert.Equal(202, paused.Status);
        Assert.False(Read(paused).GetProperty("started").GetBoolean());
        Assert.Single(woken);
        Assert.Equal("paused", Read(api.Sensor(SensorId, DateTimeOffset.UtcNow)).GetProperty("state").GetString());
    }
}

public sealed class AppApiPushTests : IDisposable
{
    private static readonly Guid Admin = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Viewer = new("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid PushSender = new("bbbbbbbb-0000-0000-0000-000000000001");
    private readonly AppApiTests _boot = new();

    public void Dispose() => _boot.Dispose();

    private static readonly string P256dh = WebPushEncryption.ToBase64Url(Enumerable.Repeat((byte)4, 65).ToArray());
    private static readonly string Auth = WebPushEncryption.ToBase64Url(new byte[16]);
    private const string Endpoint = "https://cloud.matmon.eu/api/push/v1/send/abc";

    private static JsonElement Read(ApiAnswer answer) => JsonSerializer.SerializeToElement(answer.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void The_app_registers_its_subscription_as_a_push_device_of_its_user_and_takes_it_away_again()
    {
        var store = _boot.BootFor($$"""
             "notificationSenders": [ { "id": "{{PushSender}}", "name": "Browser notifications", "kind": "Push", "enabled": true } ],
             "notificationRules": [ { "id": "cccccccc-0000-0000-0000-000000000001", "name": "Admins", "enabled": true,
               "senderId": "{{PushSender}}", "receiverId": "{{NotificationReceiverDefaults.AllAdminsReceiverId}}" } ],
            """);
        var api = new AppApi(store);
        var admin = store.FindUser(Admin)!;
        var viewer = store.FindUser(Viewer)!;

        var first = api.RegisterPush(admin, new AppPushRequest(Endpoint, P256dh, Auth, "MatMon on iPhone"));
        Assert.Equal(200, first.Status);
        Assert.True(Read(first).GetProperty("reached").GetBoolean());
        var device = Assert.Single(store.GetPushDevices(Admin));
        Assert.Equal(Endpoint, device.Endpoint);
        Assert.Equal("MatMon on iPhone", device.Name);

        // again at the next start: the same device, not a second one
        api.RegisterPush(admin, new AppPushRequest(Endpoint, P256dh, Auth));
        Assert.Equal(device.Id, Assert.Single(store.GetPushDevices(Admin)).Id);
        Assert.Equal("MatMon app", store.GetPushDevices(Admin)[0].Name);

        // a viewer is no admin: the only rule does not reach them
        var other = api.RegisterPush(viewer, new AppPushRequest(Endpoint + "2", P256dh, Auth));
        Assert.False(Read(other).GetProperty("reached").GetBoolean());

        Assert.Equal("bad_request", Read(api.RegisterPush(admin, new AppPushRequest("http://insecure", P256dh, Auth))).GetProperty("error").GetString());
        Assert.Equal("bad_request", Read(api.RegisterPush(admin, new AppPushRequest(Endpoint, "short", Auth))).GetProperty("error").GetString());
        Assert.Equal("bad_request", Read(api.RegisterPush(admin, null)).GetProperty("error").GetString());

        // the viewer cannot take the admin's device away
        Assert.False(Read(api.RemovePush(viewer, Endpoint)).GetProperty("removed").GetBoolean());
        Assert.True(Read(api.RemovePush(admin, Endpoint)).GetProperty("removed").GetBoolean());
        Assert.Empty(store.GetPushDevices(Admin));
        Assert.False(Read(api.RemovePush(admin, Endpoint)).GetProperty("removed").GetBoolean());
    }

    [Fact]
    public void Without_an_enabled_rule_with_the_browser_sender_the_app_hears_nothing_and_is_told()
    {
        var store = _boot.BootFor($$"""
             "notificationSenders": [ { "id": "{{PushSender}}", "name": "Browser notifications", "kind": "Push", "enabled": false } ],
             "notificationRules": [ { "id": "cccccccc-0000-0000-0000-000000000001", "name": "All", "enabled": true,
               "senderId": "{{PushSender}}", "receiverId": "{{NotificationReceiverDefaults.AllUsersReceiverId}}" } ],
            """);
        var answer = new AppApi(store).RegisterPush(store.FindUser(Admin)!, new AppPushRequest(Endpoint, P256dh, Auth));
        Assert.False(Read(answer).GetProperty("reached").GetBoolean());
    }
}

file sealed class AppApiTestEnvironment(string contentRoot) : IHostEnvironment
{
    public string ApplicationName { get; set; } = "Matmon.Tests";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = contentRoot;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
