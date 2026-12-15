using Matmon.Core.Domain;

namespace Matmon.Core.Telemetry;

/// <summary>
/// Storage layer for the unbounded, append-heavy telemetry data (sensor
/// observations, monitoring events and statistics buckets). This is the seam
/// that lets that data live outside the in-memory JSON workspace document so it
/// scales to hundreds of megabytes. Orchestration (deciding when to record an
/// event/alert/statistic) stays in the workspace store; this contract only
/// owns persistence and querying.
/// </summary>
public interface ITelemetryRepository
{
    // --- Sensor observations -------------------------------------------------

    void AppendObservation(SensorObservation observation);

    /// <summary>Whether the sensor has an observation stamped between the two times (inclusive) - an indexed lookup.</summary>
    bool HasObservation(Guid sensorId, DateTimeOffset fromUtc, DateTimeOffset toUtc);

    /// <summary>Most recent observation per sensor, keyed by sensor id.</summary>
    IReadOnlyDictionary<Guid, SensorObservation> GetLatestObservations();

    /// <summary>Most recent observation for a single sensor, or null if it has none.</summary>
    SensorObservation? GetLatestObservation(Guid sensorId);

    /// <summary>
    /// Actual stored raw-observation count per sensor (the "log length"). A cheap GROUP BY over the
    /// sensor index - used to spot sensors with disproportionately long logs (e.g. over-fast polling).
    /// </summary>
    IReadOnlyDictionary<Guid, int> GetObservationCountsBySensor();

    /// <summary>
    /// Observations for one sensor at or after <paramref name="fromUtc"/>,
    /// ordered ascending, optionally limited to the last <paramref name="maxCount"/>.
    /// </summary>
    IReadOnlyList<SensorObservation> GetObservations(Guid sensorId, DateTimeOffset fromUtc, int? maxCount);

    /// <summary>
    /// For every sensor that has data, its observations at or after
    /// <paramref name="fromUtc"/> (ascending, last <paramref name="maxPerSensor"/>),
    /// guaranteeing the single most recent observation is always included.
    /// </summary>
    IReadOnlyDictionary<Guid, SensorObservation[]> GetRecentObservationsBySensor(DateTimeOffset fromUtc, int maxPerSensor);

    IReadOnlyList<SensorObservation> GetAllObservations();

    /// <summary>One page of a sensor's checks, NEWEST first, optionally only those in <paramref name="states"/>
    /// (null = every state, empty = none).</summary>
    IReadOnlyList<SensorObservation> GetObservationPage(Guid sensorId, IReadOnlyCollection<SensorState>? states, int skip, int take);

    /// <summary>How many checks of the sensor are stored, per state - one GROUP BY over the sensor index.</summary>
    IReadOnlyDictionary<SensorState, int> GetObservationStateCounts(Guid sensorId);

    /// <summary>Removes observations for one sensor older than the cutoff. Returns rows removed.</summary>
    int PruneObservations(Guid sensorId, DateTimeOffset cutoffUtc);

    // --- Monitoring events ---------------------------------------------------

    void AppendEvent(MonitoringEvent monitoringEvent);

    /// <summary>The most recent <paramref name="take"/> events, newest first.</summary>
    IReadOnlyList<MonitoringEvent> GetEvents(int take);

    /// <summary>The most recent <paramref name="take"/> events of one element, newest first.</summary>
    IReadOnlyList<MonitoringEvent> GetElementEvents(Guid elementId, int take);

    /// <summary>A page of events, newest first: of one element or of all, only those strictly before <paramref name="beforeUtc"/>
    /// when given (the app API's paging). The default filters the plain queries; the SQLite store asks the database.</summary>
    IReadOnlyList<MonitoringEvent> GetEventsPage(Guid? elementId, DateTimeOffset? beforeUtc, int take) =>
        (elementId is { } id ? GetElementEvents(id, int.MaxValue) : GetEvents(int.MaxValue))
            .Where(entry => beforeUtc is not { } before || entry.TimestampUtc < before)
            .OrderByDescending(entry => entry.TimestampUtc)
            .Take(Math.Max(0, take))
            .ToList();

    IReadOnlyList<MonitoringEvent> GetAllEvents();

    int PruneEvents(DateTimeOffset cutoffUtc);

    // --- Statistics buckets --------------------------------------------------

    SensorStatisticsBucket? GetStatisticsBucket(Guid sensorId, int bucketMinutes, DateTimeOffset bucketStartUtc);

    void UpsertStatisticsBucket(SensorStatisticsBucket bucket);

    IReadOnlyList<SensorStatisticsBucket> GetStatistics(Guid sensorId);

    /// <summary>Only the buckets at or after <paramref name="fromUtc"/>. The unwindowed overload reads every
    /// bucket a sensor ever had, across every channel, and leaves the filtering to the caller - fine for a
    /// nightly e-mail, far too much for a wallboard tile that re-renders on every page load.</summary>
    IReadOnlyList<SensorStatisticsBucket> GetStatistics(Guid sensorId, DateTimeOffset fromUtc);

    IReadOnlyList<SensorStatisticsBucket> GetAllStatistics();

    int PruneStatistics(Guid sensorId, DateTimeOffset cutoffUtc);

    // --- Daily state counts (status pages) -------------------------------------

    /// <summary>Writes (or replaces) one sensor's state counts for one UTC day. Kept far longer than the statistics
    /// (a status page shows 90 days, the statistics default to 14), and tiny: one row per sensor and day.</summary>
    void UpsertDailyState(SensorDailyState state);

    IReadOnlyList<SensorDailyState> GetDailyStates(IReadOnlyCollection<Guid> sensorIds, DateOnly fromDay);

    int PruneDailyStates(DateOnly cutoffDay);

    /// <summary>Removes all telemetry (observations, statistics and events) for a deleted sensor/element. Returns rows removed.</summary>
    int PurgeSensor(Guid sensorId);

    // --- Bulk maintenance, migration and backup ------------------------------

    TelemetryCounts GetCounts();

    /// <summary>Deletes observations older than the cutoff, or all when null. Returns rows removed.</summary>
    int DeleteObservations(DateTimeOffset? olderThanUtc);

    int DeleteEvents(DateTimeOffset? olderThanUtc);

    int DeleteStatistics(DateTimeOffset? olderThanUtc);

    /// <summary>Replaces the entire observation set (used by migration and backup restore).</summary>
    void ReplaceAllObservations(IEnumerable<SensorObservation> observations);

    void ReplaceAllEvents(IEnumerable<MonitoringEvent> events);

    void ReplaceAllStatistics(IEnumerable<SensorStatisticsBucket> buckets);
}

public readonly record struct TelemetryCounts(long Observations, long Events, long Statistics)
{
    public long Total => Observations + Events + Statistics;
}
