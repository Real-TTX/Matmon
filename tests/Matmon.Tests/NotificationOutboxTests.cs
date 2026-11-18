using System.Net;
using Matmon.Core.Domain;
using Matmon.Core.Telemetry;
using Matmon.Host.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matmon.Tests;

/// <summary>
/// Notifications that cannot go out right now (the Matmon Cloud or a mail server unreachable): kept on disk without a
/// secret, tried again for up to a day (an SMS or a call only while its alert is open), and sent through the rule's
/// fallback sender once they have failed for the rule's fallback minutes.
/// </summary>
public sealed class NotificationOutboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "matmon-outbox-" + Guid.NewGuid().ToString("N"));

    public NotificationOutboxTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Retries_last_a_day_and_an_sms_only_while_its_alert_is_open()
    {
        Assert.Equal(TimeSpan.Zero, NotificationRetry.DelayBefore(0));
        Assert.Equal(TimeSpan.FromSeconds(30), NotificationRetry.DelayBefore(1));
        Assert.Equal(TimeSpan.FromMinutes(30), NotificationRetry.DelayBefore(4));
        Assert.Equal(TimeSpan.FromMinutes(30), NotificationRetry.DelayBefore(40));

        var created = DateTimeOffset.UtcNow;
        Assert.Null(NotificationRetry.GiveUpReason(created, created.AddHours(23), phone: false, raised: true, alertCurrent: true));
        Assert.NotNull(NotificationRetry.GiveUpReason(created, created.AddHours(24), phone: false, raised: true, alertCurrent: true));
        Assert.Null(NotificationRetry.GiveUpReason(created, created.AddHours(3), phone: true, raised: true, alertCurrent: true));
        Assert.NotNull(NotificationRetry.GiveUpReason(created, created.AddHours(4), phone: true, raised: true, alertCurrent: true));
        Assert.Contains("no longer open", NotificationRetry.GiveUpReason(created, created.AddMinutes(5), phone: true, raised: true, alertCurrent: false));
        // An e-mail about an alert that is over is still worth having.
        Assert.Null(NotificationRetry.GiveUpReason(created, created.AddMinutes(5), phone: false, raised: true, alertCurrent: false));

        var rule = new NotificationRule();
        Assert.False(NotificationFallback.IsDue(rule, created, created.AddHours(1)));
        rule.FallbackSenderId = Guid.NewGuid();
        Assert.False(NotificationFallback.IsDue(rule, created, created.AddMinutes(9)));
        Assert.True(NotificationFallback.IsDue(rule, created, created.AddMinutes(10)));
        rule.FallbackAfterMinutes = 30;
        Assert.False(NotificationFallback.IsDue(rule, created, created.AddMinutes(20)));
    }

    [Fact]
    public void The_outbox_survives_a_restart_and_never_holds_a_secret()
    {
        var path = Path.Combine(_dir, "notification-outbox.json");
        var context = new NotificationTemplateContext();
        context.SetValue("message", "UPS on battery");
        context.SetRawHtml("state.badge_html", "<b>Critical</b>");
        var route = new NotificationRoute("UPS", Guid.NewGuid(), null, null, "{{message}}", null, null, null);
        var delivery = new NotificationDelivery
        {
            Transport = NotificationTransport.Cloud, RuleName = "UPS", RecipientLabel = "ops@example.test",
            Content = new RenderedNotification("s", "t", "h", "x"), CloudToken = "very-secret-instance-token", CloudUrl = "https://cloud.example/notify"
        };

        var first = new NotificationOutbox(path);
        var entry = NotificationOutboxEntry.From(Guid.NewGuid(), route, context, delivery, Guid.NewGuid(), raised: true, phone: false, null, DateTimeOffset.UtcNow);
        first.Add(entry);
        entry.Attempt = 3;
        entry.LastError = "the Matmon Cloud gateway could not be reached";
        Assert.True(first.Update(entry));

        Assert.DoesNotContain("very-secret-instance-token", File.ReadAllText(path));

        var restarted = new NotificationOutbox(path);
        var loaded = Assert.Single(restarted.Snapshot());
        Assert.Equal(3, loaded.Attempt);
        Assert.Equal("UPS", loaded.Route.RuleName);
        Assert.Equal(route.SenderId, loaded.Route.SenderId);
        Assert.Equal("UPS on battery", loaded.Context().Values["message"]);
        Assert.Equal("<b>Critical</b>", loaded.Context().RawHtml["state.badge_html"]);

        Assert.True(restarted.Remove(loaded.Id));
        Assert.Empty(new NotificationOutbox(path).Snapshot());
    }

    [Fact]
    public async Task A_notification_that_cannot_go_out_waits_falls_back_and_is_sent_when_the_service_is_back()
    {
        using var telemetry = new SqliteTelemetryRepository(Path.Combine(_dir, "telemetry.db"));
        using var store = new InMemoryMonitoringWorkspaceStore(
            new OutboxTestHostEnvironment(_dir),
            new MatmonRuntimeOptions { WorkspacePath = Path.Combine(_dir, "workspace.json") },
            new MatmonAuthOptions(),
            new EphemeralDataProtectionProvider(),
            telemetry,
            NullLogger<InMemoryMonitoringWorkspaceStore>.Instance);

        var primary = store.CreateNotificationSender("Gateway");
        primary.Kind = NotificationEndpointKind.Webhook;
        primary.Webhook.EndpointUrl = "https://down.example/hook";
        var fallback = store.CreateNotificationSender("Backup webhook");
        fallback.Kind = NotificationEndpointKind.Webhook;
        fallback.Webhook.EndpointUrl = "https://up.example/hook";
        var rule = store.CreateNotificationRule("UPS");
        rule.SenderId = primary.Id;
        rule.TriggerStates.Clear();
        rule.TriggerStates.Add(SensorState.Critical);
        rule.FallbackSenderId = fallback.Id;
        rule.FallbackAfterMinutes = 10;

        var handler = new StandInHandler();
        var outbox = new NotificationOutbox(Path.Combine(_dir, "notification-outbox.json"));
        var spooler = new NotificationSpooler();
        var dispatcher = new NotificationDispatchService(
            spooler, store, new NotificationDeliveryFactory(store),
            new NotificationTransportClient(new NoMail(), new StandInHttpFactory(handler)),
            outbox, NullLogger<NotificationDispatchService>.Instance);

        spooler.Enqueue(new AlertNotificationEvent(Guid.NewGuid(), Guid.NewGuid(), SensorState.Critical, "UPS on battery", DateTimeOffset.UtcNow, NotificationTransition.Raised));
        await dispatcher.TickAsync(default);
        var waiting = Assert.Single(outbox.Snapshot());
        Assert.Equal(1, waiting.Attempt);
        Assert.Contains("could not be reached", waiting.LastError);

        // Ten minutes on: the fallback goes out, the original keeps waiting.
        var later = waiting.CreatedUtc.AddMinutes(11);
        await dispatcher.ProcessOutboxAsync(later, default);
        await dispatcher.ProcessOutboxAsync(later.AddSeconds(5), default);
        Assert.Contains(handler.Delivered, uri => uri.Host == "up.example");
        var original = Assert.Single(outbox.Snapshot());
        Assert.True(original.FallbackQueued);

        // The service is back: the original goes out too and the outbox is empty.
        handler.DownIsBack = true;
        await dispatcher.ProcessOutboxAsync(later.AddHours(1), default);
        Assert.Contains(handler.Delivered, uri => uri.Host == "down.example");
        Assert.Empty(outbox.Snapshot());
    }

    private sealed class StandInHandler : HttpMessageHandler
    {
        public List<Uri> Delivered { get; } = [];

        public bool DownIsBack { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "down.example" && !DownIsBack)
            {
                throw new HttpRequestException("Name or service not known (down.example:443)");
            }

            Delivered.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class StandInHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class NoMail : INotificationEmailSender
    {
        public Task SendAsync(EmailNotificationSettings settings, string recipient, string subject, string text, string html,
            CancellationToken cancellationToken, IReadOnlyList<EmailAttachment>? attachments = null) => Task.CompletedTask;
    }
}

file sealed class OutboxTestHostEnvironment(string contentRoot) : IHostEnvironment
{
    public string ApplicationName { get; set; } = "Matmon.Tests";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = contentRoot;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
