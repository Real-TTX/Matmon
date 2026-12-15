using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Matmon.Core.Domain;
using Matmon.Core.Sample;
using Matmon.Core.Telemetry;
using Matmon.Host.Ui;
using Microsoft.AspNetCore.DataProtection;

namespace Matmon.Host.Services;

public sealed partial class InMemoryMonitoringWorkspaceStore
{
    private readonly MonitoringInheritanceResolver _telemetryInheritanceResolver = new();

    public void RecordSensorObservation(
        Guid sensorId,
        SensorExecutionResult result,
        DateTimeOffset timestampUtc,
        MonitoringSettings? settings = null,
        string? executedByProbeId = null,
        string? executedByProbeName = null)
    {
        lock (_gate)
        {
            EnsureDefaultAlertCollection();

            var previousObservation = _telemetry.GetLatestObservation(sensorId);

            // A dependency that is down holds a failing result: recorded as Unknown with the reason, no alert. Whether this
            // sensor is itself down for its own dependents is read BEFORE the result changes it.
            var wasDown = IsDownForDependentsLocked(sensorId);
            var holding = FindHoldingDependencyLocked(sensorId, result);
            if (holding is not null)
            {
                _heldByDependency[sensorId] = (holding.Id, result.State == SensorState.Critical);
                result = result with
                {
                    State = SensorState.Unknown,
                    Message = MonitoringDependencies.HeldMessage(holding.Name, result.Message)
                };
            }
            else
            {
                _heldByDependency.Remove(sensorId);
            }

            var observation = new SensorObservation
            {
                SensorId = sensorId,
                TimestampUtc = timestampUtc,
                State = result.State,
                Value = result.Value,
                DefaultChannelKey = result.DefaultChannelKey,
                Channels = result.Channels.Select(channel => channel with { }).ToList(),
                ExecutedByProbeId = string.IsNullOrWhiteSpace(executedByProbeId) ? null : executedByProbeId.Trim(),
                ExecutedByProbeName = string.IsNullOrWhiteSpace(executedByProbeName) ? null : executedByProbeName.Trim(),
                Duration = result.Duration,
                Message = result.Message
            };

            _telemetry.AppendObservation(observation);

            if (ShouldRecordStateChangeEvent(previousObservation, result))
            {
                AddEvent(new MonitoringEvent
                {
                    TimestampUtc = timestampUtc,
                    Kind = MonitoringEventKind.StateChanged,
                    ElementId = sensorId,
                    ElementKind = MonitoringElementKind.Sensor,
                    ElementName = GetElementName(sensorId),
                    ElementPath = GetElementPath(sensorId),
                    State = result.State,
                    Message = AppendExecutionProbe(
                        BuildStateChangeMessage(previousObservation?.State, result.State, result.Message),
                        executedByProbeName,
                        executedByProbeId)
                });
            }

            // Observations + events live in SQLite (already appended above); the ONLY workspace.json state the poll
            // path touches is _document.Alerts. So only re-save when the alert sync actually changed something -
            // a healthy poll, or an active alert whose only change is its LastSeenUtc, no longer churns the file.
            bool alertsChanged;
            if (holding is not null)
            {
                // Not judged while held: an alert it already had stays as it was (Unknown is not a recovery), and a problem
                // streak starts again once the dependency is back.
                _problemSince.Remove(sensorId);
                _awaitingDependency.Remove(sensorId);
                alertsChanged = false;
            }
            else
            {
                alertsChanged = SyncSensorAlertFromObservation(sensorId, result, timestampUtc);
            }

            alertsChanged |= AfterDependencyResultLocked(sensorId, wasDown, timestampUtc);
            // Statistics roll-up and telemetry retention run out-of-band in
            // RunTelemetryMaintenance (driven by StatisticsRollupService) so the
            // polling hot path only appends the raw observation and event.
            if (alertsChanged)
            {
                QueueSave(SavePriority.Telemetry);
            }
        }
    }

    public IReadOnlyList<SensorObservation> GetSensorHistory()
    {
        return _telemetry.GetAllObservations();
    }

    public IReadOnlyList<SensorObservation> GetSensorHistory(Guid sensorId, TimeSpan? window = null, int? maxCount = null)
    {
        if (maxCount is <= 0)
        {
            return [];
        }

        var cutoffUtc = window is { } requestedWindow && requestedWindow > TimeSpan.Zero
            ? DateTimeOffset.UtcNow - requestedWindow
            : DateTimeOffset.MinValue;
        return _telemetry.GetObservations(sensorId, cutoffUtc, maxCount);
    }

    public IReadOnlyDictionary<Guid, SensorObservation> GetLatestSensorObservations()
    {
        return _telemetry.GetLatestObservations();
    }

    public bool RecordProbeObservation(
        Guid sensorId,
        SensorExecutionResult result,
        DateTimeOffset timestampUtc,
        TimeSpan duplicateTolerance,
        MonitoringSettings? settings,
        string? executedByProbeId,
        string? executedByProbeName)
    {
        // Check and record under one lock: two copies of a batch arriving at once must not both get past the check.
        lock (_gate)
        {
            if (_telemetry.HasObservation(sensorId, timestampUtc - duplicateTolerance, timestampUtc + duplicateTolerance))
            {
                return false;
            }

            RecordSensorObservation(sensorId, result, timestampUtc, settings, executedByProbeId, executedByProbeName);
            return true;
        }
    }

    public SensorObservation? GetLatestObservation(Guid sensorId)
    {
        // O(1) cache read (thread-safe in the repo); no _gate needed - the polling hot path calls this
        // per execution to feed SensorExecutionContext.PreviousObservation.
        return _telemetry.GetLatestObservation(sensorId);
    }

    public IReadOnlyDictionary<Guid, int> GetSensorObservationCounts()
    {
        return _telemetry.GetObservationCountsBySensor();
    }

    public IReadOnlyDictionary<Guid, SensorObservation[]> GetRecentSensorHistoryBySensor(TimeSpan window, int maxPerSensor)
    {
        var cutoffUtc = window > TimeSpan.Zero
            ? DateTimeOffset.UtcNow - window
            : DateTimeOffset.MinValue;
        return _telemetry.GetRecentObservationsBySensor(cutoffUtc, maxPerSensor);
    }

    public IReadOnlyList<MonitoringEvent> GetEvents(int take = 500)
    {
        return _telemetry.GetEvents(take);
    }

    public IReadOnlyList<MonitoringEvent> GetElementEvents(Guid elementId, int take = 5000)
    {
        return _telemetry.GetElementEvents(elementId, take);
    }

    public IReadOnlyList<MonitoringEvent> GetEventsPage(Guid? elementId, DateTimeOffset? beforeUtc, int take)
    {
        return _telemetry.GetEventsPage(elementId, beforeUtc, take);
    }

    public IReadOnlyList<MonitoringAlert> GetElementAlerts(Guid elementId)
    {
        lock (_gate)
        {
            return _document.Alerts
                .Where(alert => alert.ElementId == elementId)
                .Select(alert => new MonitoringAlert
                {
                    Id = alert.Id,
                    ElementId = alert.ElementId,
                    ElementKind = alert.ElementKind,
                    ElementName = alert.ElementName,
                    ElementPath = alert.ElementPath,
                    State = alert.State,
                    Message = alert.Message,
                    FirstSeenUtc = alert.FirstSeenUtc,
                    LastSeenUtc = alert.LastSeenUtc,
                    AcknowledgedUtc = alert.AcknowledgedUtc,
                    AcknowledgedBy = alert.AcknowledgedBy,
                    AcknowledgedState = alert.AcknowledgedState,
                    ResolvedUtc = alert.ResolvedUtc,
                    RecoveredUtc = alert.RecoveredUtc,
                    Escalations = alert.Escalations
                        .Select(mark => new AlertEscalationMark { RuleId = mark.RuleId, Step = mark.Step, SentUtc = mark.SentUtc })
                        .ToList()
                })
                .ToArray();
        }
    }

    public IReadOnlyList<SensorObservation> GetSensorObservationPage(Guid sensorId, IReadOnlyCollection<SensorState>? states, int skip, int take)
    {
        return _telemetry.GetObservationPage(sensorId, states, skip, take);
    }

    public IReadOnlyDictionary<SensorState, int> GetSensorObservationStateCounts(Guid sensorId)
    {
        return _telemetry.GetObservationStateCounts(sensorId);
    }

    public IReadOnlyList<SensorStatisticsBucket> GetSensorStatistics(Guid sensorId)
    {
        return _telemetry.GetStatistics(sensorId);
    }

    public IReadOnlyList<SensorStatisticsBucket> GetSensorStatistics(Guid sensorId, DateTimeOffset fromUtc)
    {
        return _telemetry.GetStatistics(sensorId, fromUtc);
    }

    public StorageTelemetryOverview GetStorageTelemetryOverview()
    {
        var counts = _telemetry.GetCounts();
        return new StorageTelemetryOverview(counts.Observations, counts.Events, counts.Statistics);
    }

    public StorageCleanupResult CleanupStorage(StorageCleanupScope scope, int olderThanDays)
    {
        if (!Enum.IsDefined(scope))
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown cleanup scope.");
        }

        if (olderThanDays < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(olderThanDays), olderThanDays, "Cleanup age must be zero or greater.");
        }

        DateTimeOffset? olderThanUtc = olderThanDays == 0
            ? null
            : DateTimeOffset.UtcNow - TimeSpan.FromDays(olderThanDays);

        var historyRemoved = ShouldCleanupHistory(scope) ? _telemetry.DeleteObservations(olderThanUtc) : 0;
        var eventsRemoved = ShouldCleanupEvents(scope) ? _telemetry.DeleteEvents(olderThanUtc) : 0;
        var statisticsRemoved = ShouldCleanupStatistics(scope) ? _telemetry.DeleteStatistics(olderThanUtc) : 0;

        return new StorageCleanupResult(historyRemoved, eventsRemoved, statisticsRemoved);
    }

    private void MigrateDocumentTelemetryIntoRepository()
    {
        _document.SensorHistory ??= [];
        _document.Events ??= [];
        _document.SensorStatistics ??= [];

        var hasDocumentTelemetry = _document.SensorHistory.Count > 0
            || _document.Events.Count > 0
            || _document.SensorStatistics.Count > 0;

        if (hasDocumentTelemetry && _telemetry.GetCounts().Total == 0)
        {
            _telemetry.ReplaceAllObservations(_document.SensorHistory);
            _telemetry.ReplaceAllEvents(_document.Events);
            _telemetry.ReplaceAllStatistics(_document.SensorStatistics);
            _logger.LogInformation(
                "Migrated telemetry from workspace into the telemetry database: {Observations} observations, {Events} events, {Statistics} statistics buckets",
                _document.SensorHistory.Count,
                _document.Events.Count,
                _document.SensorStatistics.Count);
        }

        // Telemetry now lives in the repository; never serialize it back into workspace.json.
        _document.SensorHistory = [];
        _document.Events = [];
        _document.SensorStatistics = [];
        _document.MapAssets = [];
        _document.Mibs = [];
    }

    private void AddEvent(MonitoringEvent monitoringEvent)
    {
        _telemetry.AppendEvent(monitoringEvent);
    }

    /// <summary>
    /// Recomputes the recent statistics buckets for every sensor from raw
    /// observations and applies telemetry retention (raw/statistics/events).
    /// Runs out-of-band (see <c>StatisticsRollupService</c>) so percentiles are
    /// accurate and the polling hot path stays light. Retention/granularity is
    /// the sensor's explicit override, else its per-type
    /// <see cref="SensorTelemetryProfiles"/> default.
    /// </summary>
    public TelemetryMaintenanceResult RunTelemetryMaintenance(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            var templates = _document.Templates.ToDictionary(template => template.Id);
            var sensors = EnumerateElements(_document.RootProbe).OfType<SensorElement>().ToList();

            var bucketsWritten = 0;
            var observationsPruned = 0;
            var statisticsPruned = 0;

            foreach (var sensor in sensors)
            {
                var settings = _telemetryInheritanceResolver.Resolve(BuildLineage(sensor), templates);
                var profile = SensorTelemetryProfiles.Resolve(sensor.SensorTypeKey);

                var bucketMinutes = ResolveRetentionDays(settings.StatisticsBucketMinutes, profile.StatisticsBucketMinutes);
                var channelLogOverrides = MonitoringSettings.GetChannelLogOverrides(settings);
                bucketsWritten += RecomputeRecentBuckets(sensor.Id, nowUtc, bucketMinutes, channelLogOverrides);
                RecomputeDailyStates(sensor.Id, nowUtc);

                var rawDays = ResolveRetentionDays(settings.ObservationRetentionDays, profile.RawObservationDays);
                if (rawDays > 0)
                {
                    observationsPruned += _telemetry.PruneObservations(sensor.Id, nowUtc - TimeSpan.FromDays(rawDays));
                }

                var statsDays = ResolveRetentionDays(settings.StatisticsRetentionDays, profile.StatisticsRetentionDays);
                if (statsDays > 0)
                {
                    statisticsPruned += _telemetry.PruneStatistics(sensor.Id, nowUtc - TimeSpan.FromDays(statsDays));
                }
            }

            _telemetry.PruneDailyStates(DateOnly.FromDateTime(nowUtc.UtcDateTime).AddDays(-DailyStateRetentionDays));

            var eventDays = SensorTelemetryProfiles.General.EventRetentionDays;
            var eventsPruned = eventDays > 0
                ? _telemetry.PruneEvents(nowUtc - TimeSpan.FromDays(eventDays))
                : 0;

            // Resolved alerts are Alerta-style and were never pruned, so _document.Alerts (and
            // workspace.json, and the Alerts page DOM) grew without bound. Keep every active alert,
            // but bound the resolved tail: drop resolved alerts past the event-retention window and
            // hard-cap what remains to the newest ones. The AlertRaised/Resolved events keep the
            // long-term audit trail, so pruning the alert rows loses no history.
            const int MaxResolvedAlerts = 500;
            var eventCutoff = eventDays > 0 ? nowUtc - TimeSpan.FromDays(eventDays) : (DateTimeOffset?)null;
            var keepResolved = _document.Alerts
                .Where(alert => !alert.IsActive)
                .Where(alert => eventCutoff is null || (alert.ResolvedUtc ?? alert.LastSeenUtc) >= eventCutoff.Value)
                .OrderByDescending(alert => alert.ResolvedUtc ?? alert.LastSeenUtc)
                .Take(MaxResolvedAlerts)
                .ToHashSet();
            var alertsPruned = _document.Alerts.RemoveAll(alert => !alert.IsActive && !keepResolved.Contains(alert));
            if (alertsPruned > 0)
            {
                QueueSave(SavePriority.Telemetry);
            }

            return new TelemetryMaintenanceResult(sensors.Count, bucketsWritten, observationsPruned, statisticsPruned, eventsPruned);
        }
    }

    // Recomputes the current open bucket and the previous one (to absorb late,
    // out-of-order observations from secondary probes) from raw observations.
    private int RecomputeRecentBuckets(
        Guid sensorId,
        DateTimeOffset nowUtc,
        int bucketMinutes,
        IReadOnlyDictionary<string, bool> channelLogOverrides)
    {
        if (bucketMinutes <= 0)
        {
            return 0;
        }

        var currentStart = FloorToBucket(nowUtc, bucketMinutes);
        var fromUtc = currentStart - TimeSpan.FromMinutes(bucketMinutes);
        var observations = _telemetry.GetObservations(sensorId, fromUtc, null);
        if (observations.Count == 0)
        {
            return 0;
        }

        var written = 0;
        foreach (var group in observations.GroupBy(observation => FloorToBucket(observation.TimestampUtc, bucketMinutes)))
        {
            foreach (var bucket in TelemetryRollup.AggregatePerChannel(sensorId, group.ToList(), group.Key, bucketMinutes))
            {
                _telemetry.UpsertStatisticsBucket(bucket);
                written++;
            }
        }

        return written;
    }

    /// <summary>How long the daily state counts are kept - a little over a year, for the status pages' bars.</summary>
    private const int DailyStateRetentionDays = 400;

    /// <summary>
    /// Today's and yesterday's state counts per sensor, summed from the statistics buckets that START on that UTC day
    /// (buckets are per channel, so they are deduped by start - see SensorUptime). Yesterday is redone so the last bucket
    /// of the day, closed after midnight, still lands in it. A bucket longer than a day (none of the profiles has one)
    /// would be counted on the day it starts.
    /// </summary>
    private void RecomputeDailyStates(Guid sensorId, DateTimeOffset nowUtc)
    {
        var today = DateOnly.FromDateTime(nowUtc.UtcDateTime);
        var yesterday = today.AddDays(-1);
        var from = new DateTimeOffset(yesterday.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var buckets = _telemetry.GetStatistics(sensorId, from);
        foreach (var day in new[] { yesterday, today })
        {
            var seen = new HashSet<DateTimeOffset>();
            long healthy = 0, warning = 0, critical = 0;
            foreach (var bucket in buckets)
            {
                if (DateOnly.FromDateTime(bucket.BucketStartUtc.UtcDateTime) != day || !seen.Add(bucket.BucketStartUtc))
                {
                    continue;
                }

                healthy += bucket.HealthyCount;
                warning += bucket.WarningCount;
                critical += bucket.CriticalCount;
            }

            if (healthy + warning + critical > 0)
            {
                _telemetry.UpsertDailyState(new SensorDailyState(sensorId, day, healthy, warning, critical));
            }
        }
    }

    private static int ResolveRetentionDays(int? configuredValue, int fallback)
    {
        return configuredValue is int configured && configured > 0 ? configured : fallback;
    }

    private static DateTimeOffset FloorToBucket(DateTimeOffset timestampUtc, int bucketMinutes)
    {
        var bucketSpan = TimeSpan.FromMinutes(Math.Max(bucketMinutes, 1));
        var ticks = timestampUtc.UtcTicks - (timestampUtc.UtcTicks % bucketSpan.Ticks);
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    private bool ShouldRecordStateChangeEvent(SensorObservation? previousObservation, SensorExecutionResult result)
    {
        return previousObservation is null || previousObservation.State != result.State;
    }
}

/// <summary>Summary of one <see cref="InMemoryMonitoringWorkspaceStore.RunTelemetryMaintenance"/> pass.</summary>
public readonly record struct TelemetryMaintenanceResult(
    int Sensors,
    int BucketsWritten,
    int ObservationsPruned,
    int StatisticsPruned,
    int EventsPruned);
