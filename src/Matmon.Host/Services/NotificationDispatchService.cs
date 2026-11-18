using Matmon.Core.Domain;
using Matmon.Core.Sample;

namespace Matmon.Host.Services;

/// <summary>
/// Primary-only background dispatcher: drains alert transitions from the <see cref="NotificationSpooler"/>,
/// matches them against notification rules and hands each match to <see cref="NotificationDeliveryFactory"/> (the
/// rule's sender picks the channel: SMTP, a webhook or the Matmon Cloud gateway). What could not go out waits in the
/// <see cref="NotificationOutbox"/> on disk and is retried by <see cref="NotificationRetry"/> (up to a day; an SMS or a
/// call only while its alert is open), goes to the rule's fallback sender once it has failed long enough, and a refusal
/// (a 4xx) is reported at once.
/// </summary>
public sealed class NotificationDispatchService : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(5);

    // Escalation is about minutes, not seconds - looking every 15 s is plenty and keeps the element clone off most ticks.
    private static readonly TimeSpan EscalationInterval = TimeSpan.FromSeconds(15);

    private readonly NotificationSpooler _spooler;
    private readonly IMonitoringWorkspaceStore _workspaceStore;
    private readonly NotificationDeliveryFactory _deliveryFactory;
    private readonly NotificationTransportClient _transport;
    private readonly NotificationOutbox _outbox;
    private readonly ILogger<NotificationDispatchService> _logger;

    // Anti-spam / flap suppression: cooldown per (rule, element) + one-recovery-per-episode gating.
    // Owned by the single dispatch loop (not thread-safe by design).
    private readonly NotificationThrottle _throttle = new();

    // A rule that cannot be delivered says why - once an hour per rule and reason, not on every alert. The built-in
    // browser rule is in every workspace and has no device until someone switches notifications on, and the default
    // e-mail rule has no SMTP until an admin sets one up: both used to write a warning for every single alert.
    private static readonly TimeSpan UndeliverableWarningInterval = TimeSpan.FromHours(1);
    private readonly Dictionary<(Guid Rule, string Problem), DateTimeOffset> _undeliverableWarned = [];

    private DateTimeOffset _nextEscalationCheck = DateTimeOffset.MinValue;

    public NotificationDispatchService(
        NotificationSpooler spooler,
        IMonitoringWorkspaceStore workspaceStore,
        NotificationDeliveryFactory deliveryFactory,
        NotificationTransportClient transport,
        NotificationOutbox outbox,
        ILogger<NotificationDispatchService> logger)
    {
        _spooler = spooler;
        _workspaceStore = workspaceStore;
        _deliveryFactory = deliveryFactory;
        _transport = transport;
        _outbox = outbox;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Includes a network-send timeout (TaskCanceledException) - log + keep the dispatch loop alive.
                _logger.LogError(ex, "Notification dispatch tick failed");
            }
        }
    }

    /// <summary>One pass: new alert transitions, due escalations, then everything in the outbox that is due.</summary>
    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        DrainEvents();
        ProcessEscalations();
        await ProcessOutboxAsync(DateTimeOffset.UtcNow, cancellationToken);
    }

    private void DrainEvents()
    {
        while (_spooler.TryDequeue(out var notificationEvent))
        {
            try
            {
                foreach (var entry in BuildDeliveries(notificationEvent))
                {
                    _outbox.Add(entry);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to build notifications for alert {AlertId}", notificationEvent.AlertId);
            }
        }
    }

    private List<NotificationOutboxEntry> BuildDeliveries(AlertNotificationEvent notificationEvent)
    {
        var deliveries = new List<NotificationOutboxEntry>();
        var workspace = _workspaceStore.Workspace;
        if (workspace.NotificationRules.Count == 0)
        {
            return deliveries;
        }

        var now = DateTimeOffset.UtcNow;
        // A maintenance window: the store raises no new alert, and nothing goes out for one that was already open either
        // (a re-alarm). A recovery still does - it only goes to a rule that sent the raise.
        if (notificationEvent.Transition == NotificationTransition.Raised && _workspaceStore.GetActiveMaintenance(notificationEvent.ElementId, now) is { } maintenance)
        {
            _logger.LogDebug("No notification for {Element}: maintenance window '{Window}' until {Until}", notificationEvent.ElementId, maintenance.Name, maintenance.EndsUtc);
            return deliveries;
        }

        var elementsById = _workspaceStore.GetAllElements().ToDictionary(element => element.Id);
        elementsById.TryGetValue(notificationEvent.ElementId, out var element);
        _workspaceStore.GetLatestSensorObservations().TryGetValue(notificationEvent.ElementId, out var latest);
        var alert = workspace.Alerts.FirstOrDefault(candidate => candidate.Id == notificationEvent.AlertId);

        foreach (var rule in workspace.NotificationRules)
        {
            // The sender decides the channel (e-mail, webhook, cloud) - the legacy ChannelKind used to gate this and
            // silently dropped every rule with a webhook sender.
            if (!rule.Enabled || !NotificationRuleTargeting.Matches(rule, notificationEvent.ElementId, elementsById))
            {
                continue;
            }

            if (notificationEvent.Transition == NotificationTransition.Raised)
            {
                if (rule.TriggerStates.Count > 0 && !rule.TriggerStates.Contains(notificationEvent.State))
                {
                    continue;
                }

                // Rate limit: at most Threshold raised mails per CooldownMinutes window for this rule+element
                // (Threshold null/≤0 = 1, i.e. one mail per window). Combined with the persist-until-ack model,
                // this is what stops a flapping sensor from spamming.
                if (_throttle.IsWithinCooldown(rule.Id, notificationEvent.ElementId, rule.CooldownMinutes, rule.Threshold, now))
                {
                    _logger.LogDebug("Suppressed notification for rule {Rule} on {Element} - rate limit reached", rule.Name, notificationEvent.ElementId);
                    continue;
                }
            }
            else
            {
                // Recovery: only notify a rule that actually sent the raise for this episode. This also
                // prevents flapping from spamming recovery mails (a re-raise that was cooldown-suppressed
                // never marks the episode active, so its recovery is skipped too).
                if (!_throttle.IsEpisodeActive(rule.Id, notificationEvent.ElementId))
                {
                    continue;
                }
            }

            var context = BuildContext(notificationEvent, rule, element, alert, latest, elementsById);
            var route = NotificationRoute.For(rule);
            if (!NotificationSeverity.IsCritical(context) && NotificationDeliveryFactory.IsPhoneRoute(route, workspace))
            {
                // SMS and calls are for critical problems only - a warning or a recovery is not a failure to report.
                _logger.LogDebug("Rule {Rule} sends SMS / calls for critical problems only - skipped {State}", rule.Name, notificationEvent.State);
                continue;
            }

            var (delivery, problem) = _deliveryFactory.Create(route, context, workspace);
            if (delivery is null)
            {
                LogUndeliverable(rule.Id, rule.Name, problem, now);
                continue;
            }

            deliveries.Add(NotificationOutboxEntry.From(rule.Id, route, context, delivery, notificationEvent.AlertId,
                notificationEvent.Transition == NotificationTransition.Raised, NotificationDeliveryFactory.IsPhoneRoute(route, workspace), null, now));

            // Update flap/cooldown state now that a notification is queued for this (rule, element).
            if (notificationEvent.Transition == NotificationTransition.Raised)
            {
                _throttle.MarkRaised(rule.Id, notificationEvent.ElementId, now);
            }
            else
            {
                _throttle.MarkRecovered(rule.Id, notificationEvent.ElementId);
            }
        }

        return deliveries;
    }

    private void LogUndeliverable(Guid ruleId, string ruleName, string? problem, DateTimeOffset now)
    {
        var key = (ruleId, problem ?? string.Empty);
        if (_undeliverableWarned.TryGetValue(key, out var last) && now - last < UndeliverableWarningInterval)
        {
            _logger.LogDebug("Notification rule {Rule} matched but nothing was sent: {Problem}", ruleName, problem);
            return;
        }

        _undeliverableWarned[key] = now;
        _logger.LogWarning("Notification rule {Rule} matched but nothing was sent: {Problem} (repeated at most hourly)", ruleName, problem);
    }

    /// <summary>
    /// Sends the escalation steps that are due: an alert still open, unacknowledged and not recovered after a step's
    /// minutes goes again - through the step's sender to the step's receiver (each falls back to the rule's own), with
    /// "[Escalation n]" in front of the subject. The step is marked on the alert BEFORE it is queued (persisted), so a
    /// restart neither forgets it nor sends it twice; the throttle does not apply - an escalation is rare by design.
    /// </summary>
    private void ProcessEscalations()
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _nextEscalationCheck)
        {
            return;
        }

        _nextEscalationCheck = now + EscalationInterval;
        var workspace = _workspaceStore.Workspace;
        var rules = workspace.NotificationRules.Where(rule => rule.Enabled && rule.Escalations.Count > 0).ToArray();
        var open = rules.Length == 0 ? [] : workspace.Alerts.Where(alert => alert.IsActive && !alert.IsAcknowledged && !alert.IsRecovered).ToArray();
        if (open.Length == 0)
        {
            return;
        }

        Dictionary<Guid, MonitoringElement>? elementsById = null;
        IReadOnlyDictionary<Guid, SensorObservation>? latest = null;
        foreach (var alert in open)
        {
            // In maintenance: no escalation now - a step that falls due meanwhile goes out once the window is over.
            if (_workspaceStore.IsInMaintenance(alert.ElementId, now))
            {
                continue;
            }

            foreach (var rule in rules)
            {
                var due = NotificationEscalation.DueSteps(rule, alert, now);
                if (due.Count == 0)
                {
                    continue;
                }

                elementsById ??= _workspaceStore.GetAllElements().ToDictionary(element => element.Id);
                if (!NotificationRuleTargeting.Matches(rule, alert.ElementId, elementsById))
                {
                    continue;
                }

                latest ??= _workspaceStore.GetLatestSensorObservations();
                foreach (var index in due)
                {
                    if (!_workspaceStore.TryMarkAlertEscalated(alert.Id, rule.Id, index, now))
                    {
                        continue;
                    }

                    var step = rule.Escalations[index];
                    var level = index + 1;
                    elementsById.TryGetValue(alert.ElementId, out var element);
                    latest.TryGetValue(alert.ElementId, out var observation);
                    var notificationEvent = new AlertNotificationEvent(alert.Id, alert.ElementId, alert.State, alert.Message, now, NotificationTransition.Raised);
                    var context = BuildContext(notificationEvent, rule, element, alert, observation, elementsById);
                    context.SetValue("escalation.level", level.ToString(System.Globalization.CultureInfo.InvariantCulture));

                    var prefix = $"[Escalation {level}] ";
                    var route = new NotificationRoute(
                        rule.Name,
                        step.SenderId ?? rule.SenderId,
                        step.ReceiverId ?? rule.ReceiverId,
                        step.ReceiverId is null ? rule.Recipient : null,
                        prefix + (string.IsNullOrWhiteSpace(rule.SubjectTemplate) ? NotificationTemplateCatalog.DefaultSubjectTemplate : rule.SubjectTemplate),
                        rule.TextTemplate,
                        rule.HtmlTemplate,
                        prefix + (string.IsNullOrWhiteSpace(rule.ShortTemplate) ? NotificationTemplateCatalog.DefaultShortTemplate : rule.ShortTemplate));
                    if (!NotificationSeverity.IsCritical(context) && NotificationDeliveryFactory.IsPhoneRoute(route, workspace))
                    {
                        _logger.LogDebug("Escalation {Level} of rule {Rule} is an SMS / call - critical problems only, skipped for {Element}", level, rule.Name, alert.ElementPath);
                        continue;
                    }

                    var (delivery, problem) = _deliveryFactory.Create(route, context, workspace, label: $"escalation {level}");
                    if (delivery is null)
                    {
                        _logger.LogWarning("Escalation {Level} of rule {Rule} for {Element} was not sent: {Problem}", level, rule.Name, alert.ElementPath, problem);
                        continue;
                    }

                    _outbox.Add(NotificationOutboxEntry.From(rule.Id, route, context, delivery, alert.Id, raised: true,
                        NotificationDeliveryFactory.IsPhoneRoute(route, workspace), $"escalation {level}", now));
                    _logger.LogInformation("Escalation {Level} of rule {Rule} for {Element} queued - unacknowledged for {Minutes} min",
                        level, rule.Name, alert.ElementPath, (int)(now - alert.FirstSeenUtc).TotalMinutes);
                }
            }
        }
    }

    /// <summary>
    /// Sends what is due in the outbox, oldest first. Each attempt builds the delivery afresh from the entry's route and
    /// values (the current sender, its current secret, the current cloud link). A failing entry falls back to its rule's
    /// fallback sender once it has failed for long enough - checked every tick, not only after an attempt, so the
    /// fallback is not held back by the backoff - and is given up by <see cref="NotificationRetry.GiveUpReason"/>.
    /// </summary>
    internal async Task ProcessOutboxAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_outbox.Count == 0)
        {
            return;
        }

        var workspace = _workspaceStore.Workspace;
        foreach (var entry in _outbox.Snapshot())
        {
            var rule = entry.RuleId is Guid ruleId ? workspace.NotificationRules.FirstOrDefault(candidate => candidate.Id == ruleId) : null;
            if (entry.Attempt > 0)
            {
                QueueFallbackIfDue(entry, rule, workspace, now);
            }

            if (entry.NextAttemptUtc > now)
            {
                continue;
            }

            var what = entry.Label is null ? entry.Transport.ToString().ToLowerInvariant() : $"{entry.Transport.ToString().ToLowerInvariant()}, {entry.Label}";
            var (delivery, problem) = _deliveryFactory.Create(entry.Route, entry.Context(), workspace, entry.Label);
            if (delivery is null)
            {
                // The rule's sender or receiver changed so that it cannot go out any more (deleted, switched off, the
                // cloud relay turned off) - asking again will not help.
                _outbox.Remove(entry.Id);
                _logger.LogError("Notification ({What}) for rule {Rule} to {Recipient} was dropped: {Problem}", what, entry.Route.RuleName, entry.RecipientLabel, problem);
                continue;
            }

            try
            {
                await _transport.SendAsync(delivery, cancellationToken);
                _outbox.Remove(entry.Id);
                _logger.LogInformation("Notification ({What}) sent to {Recipient} for rule {Rule}{Late}", what, delivery.RecipientLabel, delivery.RuleName,
                    entry.Attempt > 0 ? $" - after {entry.Attempt + 1} attempts, {FormatAge(now - entry.CreatedUtc)} late" : string.Empty);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (NotificationDeliveryException ex) when (!ex.Retryable)
            {
                // An answer that will not change by asking again (a 4xx): say so now instead of hours later.
                _outbox.Remove(entry.Id);
                _logger.LogError("Notification ({What}) to {Recipient} for rule {Rule} was refused - not retried: {Error}",
                    what, delivery.RecipientLabel, delivery.RuleName, ex.Message);
            }
            catch (Exception ex)
            {
                entry.Attempt++;
                entry.LastError = ex.Message;
                bool? alertCurrent = entry.AlertId is Guid alertId && workspace.Alerts.FirstOrDefault(alert => alert.Id == alertId) is { } alert
                    ? alert.IsActive && !alert.IsAcknowledged && !alert.IsRecovered
                    : null;
                var reason = NotificationRetry.GiveUpReason(entry.CreatedUtc, now, entry.Phone, entry.Raised, alertCurrent);
                if (reason is not null)
                {
                    _outbox.Remove(entry.Id);
                    _logger.LogError("Notification ({What}) to {Recipient} for rule {Rule} given up after {Attempts} attempts - {Reason}: {Error}",
                        what, delivery.RecipientLabel, delivery.RuleName, entry.Attempt, reason, ex.Message);
                    continue;
                }

                var delay = NotificationRetry.DelayBefore(entry.Attempt);
                entry.NextAttemptUtc = now + delay;
                QueueFallbackIfDue(entry, rule, workspace, now);
                _outbox.Update(entry);
                // Every attempt while the backoff is short, then only every few - a day of a dead cloud is 50 lines, not a wall.
                if (entry.Attempt <= 5 || entry.Attempt % 6 == 0)
                {
                    _logger.LogWarning("Notification ({What}) to {Recipient} for rule {Rule} failed (attempt {Attempt}); retrying in {Delay}: {Error}",
                        what, delivery.RecipientLabel, delivery.RuleName, entry.Attempt, delay, ex.Message);
                }
            }
        }
    }

    /// <summary>The rule's fallback: once a notification has failed for the rule's fallback minutes, a copy goes through the
    /// fallback sender (to the fallback receiver, else the rule's own) - once. The original keeps being tried.</summary>
    private void QueueFallbackIfDue(NotificationOutboxEntry entry, NotificationRule? rule, MonitoringWorkspaceSnapshot workspace, DateTimeOffset now)
    {
        if (entry.IsFallback || entry.FallbackQueued || rule is null || !NotificationFallback.IsDue(rule, entry.CreatedUtc, now))
        {
            return;
        }

        entry.FallbackQueued = true;
        _outbox.Update(entry);

        var route = entry.Route with
        {
            SenderId = rule.FallbackSenderId,
            ReceiverId = rule.FallbackReceiverId ?? entry.Route.ReceiverId,
            LegacyRecipient = rule.FallbackReceiverId is null ? entry.Route.LegacyRecipient : null
        };
        var context = entry.Context();
        var label = entry.Label is null ? "fallback" : $"{entry.Label}, fallback";
        var phone = NotificationDeliveryFactory.IsPhoneRoute(route, workspace);
        if (phone && !NotificationSeverity.IsCritical(context))
        {
            return; // SMS and calls stay for critical problems, as fallback too.
        }

        var (delivery, problem) = _deliveryFactory.Create(route, context, workspace, label);
        if (delivery is null)
        {
            _logger.LogWarning("The fallback of rule {Rule} could not be used: {Problem}", rule.Name, problem);
            return;
        }

        var fallback = NotificationOutboxEntry.From(rule.Id, route, context, delivery, entry.AlertId, entry.Raised, phone, label, now);
        fallback.IsFallback = true;
        _outbox.Add(fallback);
        _logger.LogWarning("Notification ({Transport}) to {Recipient} for rule {Rule} has failed for {Minutes} min ({Error}) - sending it via the fallback to {Fallback}",
            entry.Transport.ToString().ToLowerInvariant(), entry.RecipientLabel, rule.Name, (int)(now - entry.CreatedUtc).TotalMinutes, entry.LastError, delivery.RecipientLabel);
    }

    private static string FormatAge(TimeSpan age) =>
        age.TotalMinutes < 1 ? $"{(int)age.TotalSeconds} s" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min" : $"{age.TotalHours:0.#} h";

    private static NotificationTemplateContext BuildContext(
        AlertNotificationEvent notificationEvent,
        NotificationRule? rule,
        MonitoringElement? element,
        MonitoringAlert? alert,
        SensorObservation? latest,
        IReadOnlyDictionary<Guid, MonitoringElement> elementsById)
    {
        var now = DateTimeOffset.UtcNow;
        var context = new NotificationTemplateContext();
        var sensor = element as SensorElement;
        var isRecovery = notificationEvent.Transition != NotificationTransition.Raised;
        var stateLabel = isRecovery ? "Recovered" : MonitoringStatePresentation.Label(notificationEvent.State);
        var stateKey = isRecovery ? "recovered" : MonitoringStatePresentation.Key(notificationEvent.State);
        var elementPath = alert?.ElementPath ?? BuildElementPath(notificationEvent.ElementId, elementsById);
        var since = alert?.FirstSeenUtc ?? notificationEvent.TimestampUtc;

        context.SetValue("rule.name", rule?.Name ?? "Matmon.Cloud relay");
        context.SetValue("state.label", stateLabel);
        context.SetValue("state.key", stateKey);
        NotificationRendering.SetStateValues(context, notificationEvent.State, isRecovery);
        context.SetValue("message", notificationEvent.Message);
        context.SetValue("rendered_at", now);

        context.SetValue("element.id", notificationEvent.ElementId.ToString());
        context.SetValue("alert.id", (alert?.Id ?? notificationEvent.AlertId).ToString());
        context.SetValue("element.name", element?.Name ?? alert?.ElementName);
        context.SetValue("element.path", elementPath);
        context.SetValue("element.kind", (element?.Kind ?? alert?.ElementKind)?.ToString());
        context.SetValue("element.details", sensor?.Target);

        context.SetValue("sensor.name", element?.Name);
        context.SetValue("sensor.type", sensor?.SensorTypeKey);
        context.SetValue("sensor.target", sensor?.Target);

        var defaultChannel = ResolveDefaultChannel(latest);
        context.SetValue("sensor.value", latest?.Value);
        context.SetValue("sensor.unit", defaultChannel?.Unit);
        context.SetValue("sensor.value_with_unit", latest?.Value, defaultChannel?.Unit);
        context.SetValue("sensor.last_check", latest?.TimestampUtc);
        context.SetValue("channels.summary", BuildChannelSummary(latest));

        context.SetValue("problem.since", since);
        context.SetValue("problem.age", now - since);
        context.SetValue("alert.first_seen", alert?.FirstSeenUtc);
        context.SetValue("alert.last_seen", alert?.LastSeenUtc);
        context.SetValue("alert.acknowledged_at", alert?.AcknowledgedUtc);
        context.SetValue("alert.acknowledged_by", alert?.AcknowledgedBy);
        context.SetValue("alert.resolved_at", alert?.ResolvedUtc);

        var probe = ResolveProbe(notificationEvent.ElementId, elementsById);
        context.SetValue("probe.name", probe?.Name);
        context.SetValue("probe.id", probe?.ProbeId);

        context.SetRawHtml("state.badge_html", BuildStateBadgeHtml(stateLabel, notificationEvent.State));
        context.SetRawHtml("channels.table_html", BuildChannelTableHtml(latest));

        return context;
    }

    private static SensorChannelValue? ResolveDefaultChannel(SensorObservation? latest)
    {
        if (latest?.Channels is not { Count: > 0 } channels)
        {
            return null;
        }

        return channels.FirstOrDefault(channel => !channel.IsVirtual &&
                   !string.IsNullOrWhiteSpace(latest.DefaultChannelKey) &&
                   string.Equals(channel.Key, latest.DefaultChannelKey, StringComparison.OrdinalIgnoreCase))
               ?? channels.FirstOrDefault(channel => channel.IsDefault && !channel.IsVirtual)
               ?? channels.FirstOrDefault(channel => !channel.IsVirtual);
    }

    private static string BuildChannelSummary(SensorObservation? latest)
    {
        if (latest?.Channels is not { Count: > 0 } channels)
        {
            return string.Empty;
        }

        return string.Join(" · ", channels
            .Where(channel => !channel.IsVirtual && channel.Value.HasValue)
            .Take(8)
            .Select(channel => $"{ChannelLabel(channel)}: {FormatChannelValue(channel)}"));
    }

    private static string BuildChannelTableHtml(SensorObservation? latest)
    {
        if (latest?.Channels is not { Count: > 0 } channels)
        {
            return string.Empty;
        }

        var rows = channels
            .Where(channel => !channel.IsVirtual && channel.Value.HasValue)
            .Take(20)
            .Select(channel =>
                "<tr><td style=\"padding:4px 10px 4px 0;color:#6b7280;\">" +
                System.Net.WebUtility.HtmlEncode(ChannelLabel(channel)) +
                "</td><td style=\"padding:4px 0;\">" +
                System.Net.WebUtility.HtmlEncode(FormatChannelValue(channel)) +
                "</td></tr>");

        var body = string.Concat(rows);
        return string.IsNullOrEmpty(body)
            ? string.Empty
            : $"<table style=\"border-collapse:collapse;\">{body}</table>";
    }

    private static string BuildStateBadgeHtml(string stateLabel, SensorState state)
    {
        var color = state switch
        {
            SensorState.Critical => "#dc2626",
            SensorState.Warning => "#d97706",
            SensorState.Healthy => "#16a34a",
            _ => "#6b7280"
        };

        return $"<span style=\"display:inline-block;padding:4px 12px;border-radius:999px;background:{color};color:#fff;font-weight:600;font-size:13px;\">{System.Net.WebUtility.HtmlEncode(stateLabel)}</span>";
    }

    private static string ChannelLabel(SensorChannelValue channel) =>
        string.IsNullOrWhiteSpace(channel.Label) ? channel.Key : channel.Label;

    private static string FormatChannelValue(SensorChannelValue channel)
    {
        var text = channel.Value?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        return string.IsNullOrWhiteSpace(channel.Unit) ? text : $"{text} {channel.Unit}";
    }

    private static string BuildElementPath(Guid elementId, IReadOnlyDictionary<Guid, MonitoringElement> elementsById)
    {
        var names = new List<string>();
        var current = elementId;
        var guard = 0;
        while (elementsById.TryGetValue(current, out var element) && guard++ < 256)
        {
            names.Add(element.Name);
            if (element.ParentId is not Guid parent)
            {
                break;
            }

            current = parent;
        }

        names.Reverse();
        return string.Join(" / ", names);
    }

    private static ProbeElement? ResolveProbe(Guid elementId, IReadOnlyDictionary<Guid, MonitoringElement> elementsById)
    {
        var current = elementId;
        var guard = 0;
        while (elementsById.TryGetValue(current, out var element) && guard++ < 256)
        {
            if (element is ProbeElement probe)
            {
                return probe;
            }

            if (element.ParentId is not Guid parent)
            {
                break;
            }

            current = parent;
        }

        return null;
    }
}
