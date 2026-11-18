namespace Matmon.Core.Domain;

/// <summary>
/// How long a notification that could not be delivered keeps being tried. It used to be five attempts in about 40
/// minutes, held in memory only: a Matmon Cloud outage of an hour, or a restart during one, lost the alert. Now:
/// 0 s, 30 s, 2 min, 10 min, 30 min, then every 30 minutes - up to <see cref="MaxAge"/> after it was first queued; an
/// SMS or a call only up to <see cref="MaxPhoneAge"/> and only while its alert is still open, unacknowledged and not
/// recovered (an SMS about a problem that is over is worse than none).
/// </summary>
public static class NotificationRetry
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30)
    ];

    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    public static readonly TimeSpan MaxPhoneAge = TimeSpan.FromHours(4);

    /// <summary>The wait before attempt number <paramref name="attempt"/> (0 = the first).</summary>
    public static TimeSpan DelayBefore(int attempt) =>
        attempt <= 0 ? TimeSpan.Zero : attempt < Backoff.Length ? Backoff[attempt] : Backoff[^1];

    /// <summary>Why a failed notification is given up, or null to try again. <paramref name="alertCurrent"/> = its alert
    /// is still open, unacknowledged and not recovered (null = no alert to look at).</summary>
    public static string? GiveUpReason(DateTimeOffset createdUtc, DateTimeOffset now, bool phone, bool raised, bool? alertCurrent)
    {
        if (phone && raised && alertCurrent == false)
        {
            return "its alert is no longer open - an SMS or a call about it now would be out of date";
        }

        var limit = phone ? MaxPhoneAge : MaxAge;
        return now - createdUtc >= limit
            ? $"it could not be delivered for {(int)limit.TotalHours} hours"
            : null;
    }
}

/// <summary>A rule's fallback: once a notification could not be delivered for this many minutes it goes to the
/// fallback sender too.</summary>
public static class NotificationFallback
{
    public const int DefaultAfterMinutes = 10;

    public const int MaxAfterMinutes = 24 * 60;

    public static int AfterMinutes(NotificationRule rule) =>
        Math.Clamp(rule.FallbackAfterMinutes is int minutes && minutes > 0 ? minutes : DefaultAfterMinutes, 1, MaxAfterMinutes);

    public static bool IsDue(NotificationRule rule, DateTimeOffset firstFailedUtc, DateTimeOffset now) =>
        rule.FallbackSenderId is not null && now - firstFailedUtc >= TimeSpan.FromMinutes(AfterMinutes(rule));
}
