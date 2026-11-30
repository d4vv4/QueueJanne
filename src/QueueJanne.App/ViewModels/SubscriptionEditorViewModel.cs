using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QueueJanne.App.Services;
using QueueJanne.Core.Entities;
using QueueJanne.Core.ServiceBus;

namespace QueueJanne.App.ViewModels;

/// <summary>
/// Creates a subscription, or shows and changes an existing one: its settings and its rules. On a read-only connection
/// everything is shown but nothing can be saved. Saving applies only what changed; after a partial failure, saving again
/// retries what is left.
/// </summary>
public sealed partial class SubscriptionEditorViewModel : ObservableObject
{
    private readonly List<string> _deletedRules = [];
    private SubscriptionDefinition? _saved;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private string? _name;

    [ObservableProperty]
    private decimal? _maxDeliveryCount;

    [ObservableProperty]
    private string? _lockDuration;

    [ObservableProperty]
    private string? _timeToLive;

    [ObservableProperty]
    private string? _autoDeleteOnIdle;

    [ObservableProperty]
    private bool _deadLetteringOnMessageExpiration;

    [ObservableProperty]
    private bool _deadLetteringOnFilterEvaluationExceptions;

    [ObservableProperty]
    private bool _requiresSession;

    [ObservableProperty]
    private string? _forwardTo;

    [ObservableProperty]
    private string? _forwardDeadLetteredMessagesTo;

    [ObservableProperty]
    private string _status = "Active";

    [ObservableProperty]
    private string? _userMetadata;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedRule))]
    [NotifyCanExecuteChangedFor(nameof(RemoveRuleCommand))]
    private RuleEditorViewModel? _selectedRule;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddRuleCommand), nameof(RemoveRuleCommand))]
    private bool _isBusy;

    private SubscriptionEditorViewModel(ConnectionNodeViewModel connection, SubscriptionDefinition definition, IReadOnlyList<RuleDefinition> rules, bool isNew)
    {
        Connection = connection;
        TopicName = definition.TopicName;
        IsNew = isNew;
        _saved = isNew ? null : definition;
        Name = isNew ? null : definition.Name;
        MaxDeliveryCount = definition.MaxDeliveryCount;
        LockDuration = FormatDuration(definition.LockDuration);
        TimeToLive = FormatDuration(definition.DefaultMessageTimeToLive);
        AutoDeleteOnIdle = FormatDuration(definition.AutoDeleteOnIdle);
        DeadLetteringOnMessageExpiration = definition.DeadLetteringOnMessageExpiration;
        DeadLetteringOnFilterEvaluationExceptions = definition.DeadLetteringOnFilterEvaluationExceptions;
        RequiresSession = definition.RequiresSession;
        ForwardTo = definition.ForwardTo;
        ForwardDeadLetteredMessagesTo = definition.ForwardDeadLetteredMessagesTo;
        Status = definition.Status;
        UserMetadata = definition.UserMetadata;
        foreach (var rule in rules)
        {
            Rules.Add(new RuleEditorViewModel(rule, isNew ? null : rule, CanEdit));
        }

        SelectedRule = Rules.FirstOrDefault();
    }

    public ConnectionNodeViewModel Connection { get; }

    public string TopicName { get; }

    /// <summary>True until the subscription was created; only then can its name and sessions be chosen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(CanEditName), nameof(SaveLabel))]
    private bool _isNew;

    public bool CanEdit => !Connection.Profile.ReadOnly;

    public bool CanEditName => CanEdit && IsNew;

    public string SaveLabel => IsNew ? "Create" : "Save";

    public string Title => IsNew
        ? $"New subscription on {TopicName}"
        : $"Subscription {TopicName}/{Name}" + (CanEdit ? string.Empty : " (read-only connection)");

    public IReadOnlyList<string> Statuses { get; } = ["Active", "Disabled", "ReceiveDisabled"];

    public ObservableCollection<RuleEditorViewModel> Rules { get; } = [];

    public bool HasSelectedRule => SelectedRule is not null;

    /// <summary>True once changes were sent to the namespace, even when some failed, so the tree should be reloaded.</summary>
    public bool HasSaved { get; private set; }

    public static SubscriptionEditorViewModel New(ConnectionNodeViewModel connection, string topicName) =>
        new(connection, new SubscriptionDefinition(topicName, string.Empty), [RuleDefinition.All()], isNew: true);

    public static async Task<SubscriptionEditorViewModel> LoadAsync(ConnectionNodeViewModel connection, string topicName, string subscriptionName)
    {
        var definition = connection.Client.GetSubscriptionAsync(topicName, subscriptionName);
        var rules = connection.Client.GetRulesAsync(topicName, subscriptionName);
        return new(connection, await definition, await rules, isNew: false);
    }

    [RelayCommand(CanExecute = nameof(CanChangeRules))]
    private void AddRule()
    {
        var name = Enumerable.Range(1, 1000).Select(i => $"rule-{i}").First(n => !Rules.Any(r => string.Equals(r.Name, n, StringComparison.OrdinalIgnoreCase)));
        var rule = new RuleEditorViewModel(RuleDefinition.Sql(name, "1=1"), null, editable: true);
        Rules.Add(rule);
        SelectedRule = rule;
    }

    [RelayCommand(CanExecute = nameof(CanRemoveRule))]
    private void RemoveRule()
    {
        if (SelectedRule is not { } rule)
        {
            return;
        }

        if (rule.Saved is { } saved)
        {
            _deletedRules.Add(saved.Name);
        }

        var index = Rules.IndexOf(rule);
        Rules.Remove(rule);
        SelectedRule = Rules.Count == 0 ? null : Rules[Math.Min(index, Rules.Count - 1)];
    }

    private bool CanChangeRules() => CanEdit && !IsBusy;

    private bool CanRemoveRule() => CanChangeRules() && SelectedRule is not null;

    /// <summary>
    /// Validates, asks <paramref name="confirm"/> to confirm the list of changes, and applies them. Returns true when
    /// everything was saved, or nothing had changed; false when the input is invalid, the person cancelled, or a change failed.
    /// </summary>
    public async Task<bool> SaveAsync(Func<OperationPrompt, Task<IReadOnlyList<bool>?>> confirm)
    {
        Error = null;
        if (!CanEdit)
        {
            return true;
        }

        if (Check() is { } problem)
        {
            Error = problem;
            return false;
        }

        var definition = BuildDefinition();
        var rules = Rules.Select(r => (Editor: r, Rule: r.Build())).ToList();
        var changes = DescribeChanges(definition, rules.Select(r => r.Editor).ToList());
        if (changes.Count == 0)
        {
            return true;
        }

        var warnings = new List<string>();
        if (Rules.Count == 0)
        {
            warnings.Add("The subscription has no rules, so it won't receive any messages.");
        }
        else if (!IsNew && (_deletedRules.Count > 0 || Rules.Any(r => r.IsChanged)))
        {
            warnings.Add("Rules change one at a time: new rules are added first and old ones removed last, so for a moment a message can match both, but never neither.");
        }

        var prompt = new OperationPrompt(
            IsNew ? "Create subscription" : "Save subscription",
            IsNew ? "Create" : "Save",
            $"{(IsNew ? "Create" : "Change")} {TopicName}/{definition.Name} in {Connection.Profile.Name}:\n" + string.Join("\n", changes.Select(c => "• " + c)),
            warnings,
            [],
            IsDestructive: _deletedRules.Count > 0);
        if (await confirm(prompt) is null)
        {
            return false;
        }

        IsBusy = true;
        HasSaved = true;
        try
        {
            await ApplyAsync(definition, rules);
            return true;
        }
        catch (Exception ex)
        {
            Error = $"Not everything was saved: {ConnectionErrors.Explain(ex)} Save again to retry what is left.";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyAsync(SubscriptionDefinition definition, List<(RuleEditorViewModel Editor, RuleDefinition Rule)> rules)
    {
        var client = Connection.Client;
        if (IsNew)
        {
            await client.CreateSubscriptionAsync(definition, rules.Count > 0 ? rules[0].Rule : RuleDefinition.All());
            _saved = definition;
            IsNew = false;
            if (rules.Count == 0)
            {
                await client.DeleteRuleAsync(TopicName, definition.Name, RuleDefinition.DefaultName);
            }
            else
            {
                rules[0].Editor.MarkSaved(rules[0].Rule);
            }
        }
        else if (definition != _saved)
        {
            await client.UpdateSubscriptionAsync(definition);
            _saved = definition;
        }

        foreach (var (editor, rule) in rules.Where(r => r.Editor.Saved is null || !SameName(r.Editor.Saved.Name, r.Rule.Name)))
        {
            await client.CreateRuleAsync(TopicName, definition.Name, rule);
            if (editor.Saved is { } renamed)
            {
                _deletedRules.Add(renamed.Name);
            }

            editor.MarkSaved(rule);
        }

        foreach (var (editor, rule) in rules.Where(r => r.Editor.IsChanged))
        {
            await client.UpdateRuleAsync(TopicName, definition.Name, rule);
            editor.MarkSaved(rule);
        }

        foreach (var name in _deletedRules.ToList())
        {
            await client.DeleteRuleAsync(TopicName, definition.Name, name);
            _deletedRules.Remove(name);
        }
    }

    private List<string> DescribeChanges(SubscriptionDefinition definition, IReadOnlyList<RuleEditorViewModel> rules)
    {
        var changes = new List<string>();
        if (IsNew)
        {
            changes.Add(definition.RequiresSession ? "a new subscription that requires sessions" : "a new subscription");
        }
        else if (_saved is { } saved && definition != saved)
        {
            changes.Add("its settings: " + string.Join(", ", SettingChanges(saved, definition)));
        }

        foreach (var rule in rules)
        {
            if (rule.Saved is null)
            {
                changes.Add($"add rule '{rule.Name}': {rule.FilterText}");
            }
            else if (!SameName(rule.Saved.Name, rule.Name?.Trim() ?? string.Empty))
            {
                changes.Add($"rename rule '{rule.Saved.Name}' to '{rule.Name}': {rule.FilterText}");
            }
            else if (rule.IsChanged)
            {
                changes.Add($"change rule '{rule.Name}': {rule.FilterText}");
            }
        }

        changes.AddRange(_deletedRules.Select(name => $"delete rule '{name}'"));
        return changes;
    }

    private static IEnumerable<string> SettingChanges(SubscriptionDefinition before, SubscriptionDefinition after)
    {
        if (before.MaxDeliveryCount != after.MaxDeliveryCount) yield return $"max delivery count {after.MaxDeliveryCount}";
        if (before.LockDuration != after.LockDuration) yield return $"lock duration {FormatDuration(after.LockDuration)}";
        if (before.DefaultMessageTimeToLive != after.DefaultMessageTimeToLive) yield return $"time to live {FormatDuration(after.DefaultMessageTimeToLive) ?? "never"}";
        if (before.AutoDeleteOnIdle != after.AutoDeleteOnIdle) yield return $"delete when idle {FormatDuration(after.AutoDeleteOnIdle) ?? "never"}";
        if (before.DeadLetteringOnMessageExpiration != after.DeadLetteringOnMessageExpiration) yield return $"dead-letter expired messages {(after.DeadLetteringOnMessageExpiration ? "on" : "off")}";
        if (before.DeadLetteringOnFilterEvaluationExceptions != after.DeadLetteringOnFilterEvaluationExceptions) yield return $"dead-letter filter errors {(after.DeadLetteringOnFilterEvaluationExceptions ? "on" : "off")}";
        if (before.ForwardTo != after.ForwardTo) yield return $"forward to {after.ForwardTo ?? "nothing"}";
        if (before.ForwardDeadLetteredMessagesTo != after.ForwardDeadLetteredMessagesTo) yield return $"forward dead letters to {after.ForwardDeadLetteredMessagesTo ?? "nothing"}";
        if (before.Status != after.Status) yield return $"status {after.Status}";
        if (before.UserMetadata != after.UserMetadata) yield return "user metadata";
    }

    private string? Check()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return "Give the subscription a name.";
        }

        if (Name.Trim().Length > 50 || Name.Trim().IndexOfAny(['/', '\\', '?', '#', ' ']) >= 0)
        {
            return "A subscription name has at most 50 characters and no spaces, /, \\, ? or #.";
        }

        if (MaxDeliveryCount is not >= 1m)
        {
            return "Max delivery count must be at least 1.";
        }

        if (ParseDuration(LockDuration) is not { } lockDuration || lockDuration < TimeSpan.FromSeconds(5) || lockDuration > TimeSpan.FromMinutes(5))
        {
            return "Lock duration must be between 00:00:05 and 00:05:00.";
        }

        if (!IsDuration(TimeToLive) || !IsDuration(AutoDeleteOnIdle))
        {
            return "Write durations as d.hh:mm:ss, for example 14.00:00:00, or leave them empty for never.";
        }

        if (ParseDuration(AutoDeleteOnIdle) is { } idle && idle != TimeSpan.MaxValue && idle < TimeSpan.FromMinutes(5))
        {
            return "Delete when idle must be at least 00:05:00.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in Rules)
        {
            if (rule.Check() is { } problem)
            {
                SelectedRule = rule;
                return problem;
            }

            if (!names.Add(rule.Name!.Trim()))
            {
                SelectedRule = rule;
                return $"Two rules are called '{rule.Name!.Trim()}'.";
            }
        }

        return null;
    }

    private SubscriptionDefinition BuildDefinition() => new(TopicName, Name!.Trim())
    {
        MaxDeliveryCount = (int)MaxDeliveryCount!.Value,
        LockDuration = ParseDuration(LockDuration)!.Value,
        DefaultMessageTimeToLive = ParseDuration(TimeToLive)!.Value,
        AutoDeleteOnIdle = ParseDuration(AutoDeleteOnIdle)!.Value,
        DeadLetteringOnMessageExpiration = DeadLetteringOnMessageExpiration,
        DeadLetteringOnFilterEvaluationExceptions = DeadLetteringOnFilterEvaluationExceptions,
        RequiresSession = _saved?.RequiresSession ?? RequiresSession,
        ForwardTo = Clean(ForwardTo),
        ForwardDeadLetteredMessagesTo = Clean(ForwardDeadLetteredMessagesTo),
        Status = Status,
        UserMetadata = Clean(UserMetadata),
    };

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsDuration(string? text) => ParseDuration(text) is not null;

    /// <summary>Empty means never (<see cref="TimeSpan.MaxValue"/>); null means the text isn't a duration.</summary>
    internal static TimeSpan? ParseDuration(string? text) =>
        string.IsNullOrWhiteSpace(text) ? TimeSpan.MaxValue
        : TimeSpan.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var value) && value > TimeSpan.Zero ? value
        : null;

    internal static string? FormatDuration(TimeSpan value) =>
        value >= TimeSpan.FromDays(3650) ? null : value.ToString("c", CultureInfo.InvariantCulture);
}

/// <summary>One rule in the subscription editor, as text: a SQL expression, or correlation lines, and an optional action.</summary>
public sealed partial class RuleEditorViewModel : ObservableObject
{
    private const string SystemPrefix = "sys.";

    private string _savedText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText))]
    private string? _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText), nameof(IsSql))]
    private bool _isCorrelation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText))]
    private string? _sqlText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilterText))]
    private string? _correlationText;

    [ObservableProperty]
    private string? _actionText;

    public RuleEditorViewModel(RuleDefinition rule, RuleDefinition? saved, bool editable)
    {
        IsEditable = editable;
        Name = rule.Name;
        IsCorrelation = rule.Kind == RuleFilterKind.Correlation;
        SqlText = rule.Kind == RuleFilterKind.Sql ? rule.SqlExpression : null;
        CorrelationText = rule.Correlation is { } correlation ? FormatCorrelation(correlation) : null;
        ActionText = rule.Action;
        if (saved is not null)
        {
            MarkSaved(saved);
        }
    }

    public bool IsEditable { get; }

    /// <summary>The rule as it is on the server, or null for a rule that wasn't created yet.</summary>
    public RuleDefinition? Saved { get; private set; }

    public bool IsSql
    {
        get => !IsCorrelation;
        set => IsCorrelation = !value;
    }

    public bool IsChanged => Saved is not null && CurrentText() != _savedText;

    public string FilterText => TryBuild(out var rule, out _) ? rule.FilterText : "(not valid yet)";

    public override string ToString() => Name ?? string.Empty;

    internal string? Check() => TryBuild(out _, out var problem) ? null : problem;

    internal RuleDefinition Build() => TryBuild(out var rule, out var problem) ? rule : throw new InvalidOperationException(problem);

    internal void MarkSaved(RuleDefinition rule)
    {
        Saved = rule;
        _savedText = CurrentText();
    }

    private string CurrentText() => string.Join("\u0001", Name?.Trim(), IsCorrelation, SqlText?.Trim(), CorrelationText?.Trim(), ActionText?.Trim());

    private bool TryBuild(out RuleDefinition rule, out string? problem)
    {
        rule = RuleDefinition.All();
        var name = Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 50)
        {
            problem = "Every rule needs a name of at most 50 characters.";
            return false;
        }

        var action = string.IsNullOrWhiteSpace(ActionText) ? null : ActionText.Trim();
        if (!IsCorrelation)
        {
            if (string.IsNullOrWhiteSpace(SqlText))
            {
                problem = $"Rule '{name}' needs a SQL filter, for example 1=1 for every message.";
                return false;
            }

            rule = RuleDefinition.Sql(name, SqlText.Trim(), action);
            problem = null;
            return true;
        }

        if (!SendMessageViewModel.TryParseProperties(CorrelationText, out var properties, out problem))
        {
            problem = $"Rule '{name}': {problem}";
            return false;
        }

        var system = new Dictionary<string, string>(StringComparer.Ordinal);
        var application = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in properties)
        {
            if (!key.StartsWith(SystemPrefix, StringComparison.OrdinalIgnoreCase))
            {
                application[key] = value;
                continue;
            }

            var systemName = CorrelationFilterDefinition.SystemProperties.FirstOrDefault(p => string.Equals(p, key[SystemPrefix.Length..], StringComparison.OrdinalIgnoreCase));
            if (systemName is null)
            {
                problem = $"Rule '{name}': a correlation filter can match {string.Join(", ", CorrelationFilterDefinition.SystemProperties.Select(p => SystemPrefix + p))}, not {key}.";
                return false;
            }

            system[systemName] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        if (system.Count == 0 && application.Count == 0)
        {
            problem = $"Rule '{name}' needs at least one property to match.";
            return false;
        }

        rule = new RuleDefinition(name, RuleFilterKind.Correlation, string.Empty, new CorrelationFilterDefinition(system, application), action);
        problem = null;
        return true;
    }

    internal static string FormatCorrelation(CorrelationFilterDefinition correlation) => string.Join('\n',
        correlation.System.Select(p => $"{SystemPrefix}{p.Key} = \"{p.Value}\"")
            .Concat(correlation.Application.Select(p => $"{p.Key} = {FormatValue(p.Value)}")));

    private static string FormatValue(object? value) => value switch
    {
        bool flag => flag ? "true" : "false",
        string text => $"\"{text}\"",
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => $"\"{value}\"",
    };
}
