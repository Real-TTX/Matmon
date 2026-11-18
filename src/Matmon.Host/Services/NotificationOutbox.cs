using System.Text.Json;
using System.Text.Json.Serialization;
using Matmon.Core.Domain;

namespace Matmon.Host.Services;

/// <summary>
/// One notification waiting to go out. It keeps what it was MADE from - the rule's route (sender, receiver, templates)
/// and the template values of the alert - never the built request: the SMTP password, a webhook's secret and the cloud
/// token are looked up again for every attempt, so nothing secret is written to the outbox file, and a sender fixed in
/// the meantime is used at the next attempt.
/// </summary>
public sealed class NotificationOutboxEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? RuleId { get; set; }

    public required NotificationRoute Route { get; set; }

    public Dictionary<string, string> Values { get; set; } = [];

    public Dictionary<string, string> RawHtml { get; set; } = [];

    /// <summary>"escalation 2", "fallback" and the like.</summary>
    public string? Label { get; set; }

    public Guid? AlertId { get; set; }

    /// <summary>A "raised" notification (false = a recovery).</summary>
    public bool Raised { get; set; } = true;

    /// <summary>An SMS or a call - given up once its alert is over.</summary>
    public bool Phone { get; set; }

    public NotificationTransport Transport { get; set; }

    public string RecipientLabel { get; set; } = string.Empty;

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public int Attempt { get; set; }

    public DateTimeOffset NextAttemptUtc { get; set; } = DateTimeOffset.UtcNow;

    public string? LastError { get; set; }

    /// <summary>The rule's fallback was queued for this one already.</summary>
    public bool FallbackQueued { get; set; }

    /// <summary>This entry IS a fallback (it never falls back itself).</summary>
    public bool IsFallback { get; set; }

    public static NotificationOutboxEntry From(Guid? ruleId, NotificationRoute route, NotificationTemplateContext context, NotificationDelivery delivery,
        Guid? alertId, bool raised, bool phone, string? label, DateTimeOffset now) => new()
    {
        RuleId = ruleId,
        Route = route,
        Values = new Dictionary<string, string>(context.Values, StringComparer.OrdinalIgnoreCase),
        RawHtml = new Dictionary<string, string>(context.RawHtml, StringComparer.OrdinalIgnoreCase),
        Label = label,
        AlertId = alertId,
        Raised = raised,
        Phone = phone,
        Transport = delivery.Transport,
        RecipientLabel = delivery.RecipientLabel,
        CreatedUtc = now,
        NextAttemptUtc = now
    };

    public NotificationTemplateContext Context()
    {
        var context = new NotificationTemplateContext();
        foreach (var (key, value) in Values)
        {
            context.SetValue(key, value);
        }

        foreach (var (key, value) in RawHtml)
        {
            context.SetRawHtml(key, value);
        }

        return context;
    }
}

/// <summary>
/// The notifications waiting to go out, kept on disk beside the workspace (<c>notification-outbox.json</c>), so a
/// Matmon Cloud outage - or an SMTP server that is down - survives a restart of the instance (an update, a reboot)
/// instead of losing the alert. Rewritten whole on every change (it holds a handful of entries; at most
/// <see cref="MaxEntries"/>, the oldest dropped). Instance-bound: never in a backup.
/// </summary>
public sealed class NotificationOutbox
{
    public const int MaxEntries = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly ILogger<NotificationOutbox>? _logger;
    private List<NotificationOutboxEntry> _entries = [];
    private bool _loaded;

    public NotificationOutbox(string? path, ILogger<NotificationOutbox>? logger = null)
    {
        _path = path;
        _logger = logger;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                return _entries.Count;
            }
        }
    }

    /// <summary>Copies, oldest first - change them through <see cref="Update"/>.</summary>
    public IReadOnlyList<NotificationOutboxEntry> Snapshot()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _entries.OrderBy(entry => entry.CreatedUtc).Select(Clone).ToList();
        }
    }

    public void Add(NotificationOutboxEntry entry)
    {
        lock (_gate)
        {
            EnsureLoaded();
            _entries.Add(entry);
            if (_entries.Count > MaxEntries)
            {
                var dropped = _entries.OrderBy(candidate => candidate.CreatedUtc).Take(_entries.Count - MaxEntries).ToHashSet();
                _entries.RemoveAll(dropped.Contains);
                _logger?.LogWarning("Notification outbox full - dropped the {Count} oldest waiting notification(s)", dropped.Count);
            }

            SaveLocked();
        }
    }

    /// <summary>Writes the changed entry back (matched by id); false when it is gone (discarded meanwhile).</summary>
    public bool Update(NotificationOutboxEntry entry)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var index = _entries.FindIndex(candidate => candidate.Id == entry.Id);
            if (index < 0)
            {
                return false;
            }

            _entries[index] = Clone(entry);
            SaveLocked();
            return true;
        }
    }

    public bool Remove(Guid id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_entries.RemoveAll(entry => entry.Id == id) == 0)
            {
                return false;
            }

            SaveLocked();
            return true;
        }
    }

    /// <summary>Try every waiting notification at the next tick.</summary>
    public int RetryNow(DateTimeOffset now)
    {
        lock (_gate)
        {
            EnsureLoaded();
            foreach (var entry in _entries)
            {
                entry.NextAttemptUtc = now;
            }

            SaveLocked();
            return _entries.Count;
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (_path is null || !File.Exists(_path))
        {
            return;
        }

        try
        {
            _entries = JsonSerializer.Deserialize<List<NotificationOutboxEntry>>(File.ReadAllText(_path), JsonOptions) ?? [];
            if (_entries.Count > 0)
            {
                _logger?.LogInformation("{Count} notification(s) from before the restart are waiting to be sent", _entries.Count);
            }
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "The notification outbox {Path} could not be read - starting empty", _path);
            _entries = [];
        }
    }

    private void SaveLocked()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries, JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception exception)
        {
            // The memory copy still sends; only the restart safety is lost.
            _logger?.LogWarning(exception, "The notification outbox could not be written to {Path}", _path);
        }
    }

    private static NotificationOutboxEntry Clone(NotificationOutboxEntry entry) =>
        JsonSerializer.Deserialize<NotificationOutboxEntry>(JsonSerializer.Serialize(entry, JsonOptions), JsonOptions)!;
}
