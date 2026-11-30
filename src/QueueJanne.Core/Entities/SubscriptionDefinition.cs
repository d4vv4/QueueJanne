namespace QueueJanne.Core.Entities;

/// <summary>The settings of a subscription that can be set when creating it or changed later.</summary>
public sealed record SubscriptionDefinition(string TopicName, string Name)
{
    public int MaxDeliveryCount { get; init; } = 10;

    public TimeSpan LockDuration { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary><see cref="TimeSpan.MaxValue"/> means messages never expire.</summary>
    public TimeSpan DefaultMessageTimeToLive { get; init; } = TimeSpan.MaxValue;

    /// <summary><see cref="TimeSpan.MaxValue"/> means the subscription is never deleted for being idle.</summary>
    public TimeSpan AutoDeleteOnIdle { get; init; } = TimeSpan.MaxValue;

    public bool DeadLetteringOnMessageExpiration { get; init; }

    public bool DeadLetteringOnFilterEvaluationExceptions { get; init; } = true;

    /// <summary>Can only be chosen when the subscription is created.</summary>
    public bool RequiresSession { get; init; }

    public string? ForwardTo { get; init; }

    public string? ForwardDeadLetteredMessagesTo { get; init; }

    /// <summary><c>Active</c>, <c>Disabled</c> or <c>ReceiveDisabled</c>.</summary>
    public string Status { get; init; } = "Active";

    public string? UserMetadata { get; init; }

    public string Path => $"{TopicName}/subscriptions/{Name}";
}

public enum RuleFilterKind
{
    Sql,
    Correlation,
}

/// <summary>A subscription rule. A SQL filter is kept as its expression; true and false filters read as <c>1=1</c> and <c>1=0</c>.</summary>
public sealed record RuleDefinition(string Name, RuleFilterKind Kind, string SqlExpression, CorrelationFilterDefinition? Correlation, string? Action)
{
    public const string DefaultName = "$Default";

    public static RuleDefinition Sql(string name, string expression, string? action = null) => new(name, RuleFilterKind.Sql, expression, null, action);

    public static RuleDefinition All(string name = DefaultName) => Sql(name, "1=1");

    public string FilterText => Kind == RuleFilterKind.Correlation
        ? "Correlation: " + (Correlation?.Describe() is { Length: > 0 } text ? text : "(empty)")
        : SqlExpression.Trim() switch
        {
            "1=1" => "1=1 (every message)",
            "1=0" => "1=0 (no messages)",
            var sql => sql,
        };
}

/// <summary>
/// A correlation filter: exact matches on system properties (keys from <see cref="SystemProperties"/>) and on application
/// properties, whose values keep their type.
/// </summary>
public sealed record CorrelationFilterDefinition(IReadOnlyDictionary<string, string> System, IReadOnlyDictionary<string, object?> Application)
{
    public static readonly IReadOnlyList<string> SystemProperties =
        ["CorrelationId", "MessageId", "To", "ReplyTo", "Subject", "SessionId", "ReplyToSessionId", "ContentType"];

    public string Describe() => string.Join(" AND ", System.Select(p => $"{p.Key} = '{p.Value}'").Concat(Application.Select(p => $"{p.Key} = '{p.Value}'")));
}
