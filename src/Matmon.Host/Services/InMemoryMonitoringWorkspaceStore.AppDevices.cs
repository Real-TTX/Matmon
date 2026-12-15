using Matmon.Core.Domain;

namespace Matmon.Host.Services;

// Apps signed in by device sign-in (the iPhone app, /api/app/v1): one AppDevice per signed-in app, its token kept as a hash
// only. Instance-bound - stripped from every backup package - and removed with its user.
public sealed partial class InMemoryMonitoringWorkspaceStore
{
    /// <summary>At most this many apps per user; the oldest go (a phone signed in again and again leaves no pile).</summary>
    public const int MaxAppDevicesPerUser = 20;

    /// <summary>An app's "last used" is written at most this often (every call would rewrite workspace.json).</summary>
    private static readonly TimeSpan AppDeviceUseSaveInterval = TimeSpan.FromMinutes(10);

    public AppDeviceIssue CreateAppDevice(Guid userId, string? name, string? client)
    {
        var secret = AppDeviceSecret.Generate();
        var cleanName = (name ?? string.Empty).Trim();
        var cleanClient = (client ?? string.Empty).Trim();
        var device = new AppDevice
        {
            UserId = userId,
            Name = cleanName.Length == 0 ? "App" : cleanName[..Math.Min(cleanName.Length, 80)],
            Client = cleanClient.Length == 0 ? "app" : cleanClient[..Math.Min(cleanClient.Length, 40)],
            TokenHash = AppDeviceSecret.Hash(secret),
            CreatedUtc = DateTimeOffset.UtcNow
        };

        lock (_gate)
        {
            if (!_document.Users.Any(user => user.Id == userId && user.IsEnabled))
            {
                throw new InvalidOperationException("Unknown user.");
            }

            _document.AppDevices ??= [];
            _document.AppDevices.Add(device);
            var mine = _document.AppDevices.Where(candidate => candidate.UserId == userId).OrderByDescending(candidate => candidate.CreatedUtc).ToList();
            foreach (var extra in mine.Skip(MaxAppDevicesPerUser))
            {
                _document.AppDevices.Remove(extra);
            }

            QueueSave(SavePriority.Configuration);
        }

        return new AppDeviceIssue(device.Clone(), secret);
    }

    public IReadOnlyList<AppDevice> GetAppDevices(Guid userId)
    {
        lock (_gate)
        {
            return (_document.AppDevices ?? []).Where(device => device.UserId == userId)
                .OrderByDescending(device => device.CreatedUtc)
                .Select(device => device.Clone())
                .ToList();
        }
    }

    public int CountAppDevices()
    {
        lock (_gate)
        {
            return _document.AppDevices?.Count ?? 0;
        }
    }

    public bool RemoveAppDevice(Guid deviceId, Guid? userId)
    {
        lock (_gate)
        {
            if (_document.AppDevices?.RemoveAll(device => device.Id == deviceId && (userId is null || device.UserId == userId)) is not > 0)
            {
                return false;
            }

            QueueSave(SavePriority.Configuration);
            return true;
        }
    }

    public AppDeviceCheck CheckAppDeviceToken(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return new AppDeviceCheck(AppDeviceCheckResult.Missing, null, null);
        }
        if (!secret.Trim().StartsWith(AppDeviceSecret.Marker, StringComparison.Ordinal))
        {
            return new AppDeviceCheck(AppDeviceCheckResult.Invalid, null, null);
        }

        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            // every stored hash is compared (constant time each), so how long it takes says nothing about which matched
            AppDevice? found = null;
            foreach (var candidate in _document.AppDevices ?? [])
            {
                if (AppDeviceSecret.Matches(candidate.TokenHash, secret) && found is null)
                {
                    found = candidate;
                }
            }

            var user = found is null ? null : _document.Users.FirstOrDefault(candidate => candidate.Id == found.UserId);
            if (found is null || user is null || !user.IsEnabled)
            {
                return new AppDeviceCheck(AppDeviceCheckResult.Invalid, null, null);
            }

            if (found.LastUsedUtc is not { } last || now - last >= AppDeviceUseSaveInterval)
            {
                found.LastUsedUtc = now;
                QueueSave(SavePriority.Telemetry); // a timestamp: no hurry
            }

            return new AppDeviceCheck(AppDeviceCheckResult.Ok, found.Clone(), CloneUser(user));
        }
    }

}

/// <summary>An app just signed in: the stored record and its token, which goes to the app once and is never shown again.</summary>
public sealed record AppDeviceIssue(AppDevice Device, string Secret);

public enum AppDeviceCheckResult { Ok, Missing, Invalid }

/// <summary>The outcome of checking an app token: on Ok the app and its (enabled) user.</summary>
public sealed record AppDeviceCheck(AppDeviceCheckResult Result, AppDevice? Device, MatmonUser? User);
