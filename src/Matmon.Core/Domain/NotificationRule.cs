namespace Matmon.Core.Domain;

public sealed class NotificationRule
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public Guid? SenderId { get; set; }

    public Guid? ReceiverId { get; set; }

    public NotificationChannelKind ChannelKind { get; set; } = NotificationChannelKind.Email;

    public string Recipient { get; set; } = string.Empty;

    public Guid? TargetElementId { get; set; }

    /// <summary>
    /// Alternative to <see cref="TargetElementId"/>: the rule covers every sensor whose EFFECTIVE tags (its own
    /// plus every ancestor's) include this tag - "production" across folders, probes and sites the tree has no
    /// single node for. Mutually exclusive with the element target; <see cref="IncludeDescendants"/> does not
    /// apply, because tags already cascade.
    /// </summary>
    public string? TargetTag { get; set; }

    public bool IncludeDescendants { get; set; } = true;

    public List<SensorState> TriggerStates { get; set; } = [];

    /// <summary>
    /// Rolling suppression window in minutes. Together with <see cref="Threshold"/> this is a rate limit:
    /// at most <see cref="Threshold"/> "raised" mails per (rule, element) within this window. Null / ≤0 = no
    /// suppression.
    /// </summary>
    public int? CooldownMinutes { get; set; }

    /// <summary>
    /// Max number of "raised" mails allowed per <see cref="CooldownMinutes"/> window (per rule+element).
    /// Null / ≤0 is treated as 1 - i.e. the classic "one mail per window" cooldown (backward compatible).
    /// </summary>
    public int? Threshold { get; set; }

    public string SubjectTemplate { get; set; } = string.Empty;

    public string TextTemplate { get; set; } = string.Empty;

    public string HtmlTemplate { get; set; } = string.Empty;

    /// <summary>The one-line message for channels that show a line, not a mail - push, chat (<c>{{summary}}</c> in a
    /// webhook template). Empty = <see cref="NotificationTemplateCatalog.DefaultShortTemplate"/>.</summary>
    public string ShortTemplate { get; set; } = string.Empty;

    /// <summary>Who else hears about an alert nobody acknowledges (see <see cref="NotificationEscalation"/>). Empty = no
    /// escalation.</summary>
    public List<NotificationEscalationStep> Escalations { get; set; } = [];

    /// <summary>Where a notification of this rule goes instead when it could not be delivered for
    /// <see cref="FallbackAfterMinutes"/> minutes (the Matmon Cloud unreachable, an SMTP server down): another sender,
    /// and optionally another receiver (null = the rule's own). Null = no fallback. The original keeps being retried.</summary>
    public Guid? FallbackSenderId { get; set; }

    public Guid? FallbackReceiverId { get; set; }

    /// <summary>Minutes of failed attempts before the fallback goes out. Null = <see cref="NotificationFallback.DefaultAfterMinutes"/>.</summary>
    public int? FallbackAfterMinutes { get; set; }
}

/// <summary>
/// One escalation step: when an alert this rule covers is still open, unacknowledged and not recovered
/// <see cref="AfterMinutes"/> after it was raised, notify again - through <see cref="SenderId"/> to
/// <see cref="ReceiverId"/> (each null = the rule's own), e.g. the team lead's phone after 15 minutes.
/// </summary>
public sealed class NotificationEscalationStep
{
    public int AfterMinutes { get; set; }

    public Guid? SenderId { get; set; }

    public Guid? ReceiverId { get; set; }
}
