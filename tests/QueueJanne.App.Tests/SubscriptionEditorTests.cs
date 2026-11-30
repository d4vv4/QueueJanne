using QueueJanne.App.ViewModels;
using QueueJanne.Core.Entities;
using QueueJanne.Core.Messages;
using static QueueJanne.App.Tests.TestApp;

namespace QueueJanne.App.Tests;

public class SubscriptionEditorTests
{
    [Fact]
    public Task New_subscription_is_created_with_its_rules_and_selected_in_the_tree() => Run(async () =>
    {
        var (window, viewModel, dialogs) = await OpenDemoAsync();
        var connection = viewModel.Connections[0];
        viewModel.SelectedNode = connection.FindEntity("billing-events");
        dialogs.EditSubscription = async editor =>
        {
            editor.Name = "test-copy";
            editor.MaxDeliveryCount = 3;
            editor.TimeToLive = "1.00:00:00";
            var first = editor.Rules[0];
            first.Name = "pos-refunds";
            first.IsCorrelation = true;
            first.CorrelationText = "sys.Subject = \"RefundRequested\"\nsource = \"pos\"\nretries = 3";
            editor.AddRuleCommand.Execute(null);
            editor.SelectedRule!.SqlText = "region = 'eu'";
            editor.SelectedRule.ActionText = "SET copied = 'yes'";
            Assert.True(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        };

        await viewModel.NewSubscriptionCommand.ExecuteAsync(null);

        Assert.Equal("billing-events/subscriptions/test-copy", (viewModel.SelectedNode as EntityNodeViewModel)?.Entity.Path);
        var prompt = Assert.Single(dialogs.Prompts);
        Assert.Contains("add rule 'rule-1': region = 'eu'", prompt.Summary);
        var rules = await connection.Client.GetRulesAsync("billing-events", "test-copy");
        Assert.Equal(["pos-refunds", "rule-1"], rules.Select(r => r.Name));
        Assert.Equal("RefundRequested", rules[0].Correlation!.System["Subject"]);
        Assert.Equal(3L, rules[0].Correlation!.Application["retries"]);
        Assert.Equal("SET copied = 'yes'", rules[1].Action);
        var settings = await connection.Client.GetSubscriptionAsync("billing-events", "test-copy");
        Assert.Equal(3, settings.MaxDeliveryCount);
        Assert.Equal(TimeSpan.FromDays(1), settings.DefaultMessageTimeToLive);
        window.Close();
    });

    [Fact]
    public Task Editing_shows_the_rules_and_saves_only_what_changed() => Run(async () =>
    {
        var (window, viewModel, dialogs) = await OpenDemoAsync();
        var connection = viewModel.Connections[0];
        viewModel.SelectedNode = connection.FindEntity("billing-events/subscriptions/audit");
        dialogs.EditSubscription = async editor =>
        {
            Assert.Equal(["pos-only", "refunds"], editor.Rules.Select(r => r.Name));
            Assert.Equal("Correlation: source = 'pos'", editor.Rules[0].FilterText);
            Assert.Equal("source = \"pos\"", editor.Rules[0].CorrelationText);
            Assert.Equal("SET audited = 'true'", editor.Rules[1].ActionText);

            editor.Rules[0].Name = "pos-and-web";
            editor.Rules[0].CorrelationText = "source = \"web\"";
            editor.SelectedRule = editor.Rules[1];
            editor.RemoveRuleCommand.Execute(null);
            Assert.True(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        };

        await viewModel.EditSubscriptionCommand.ExecuteAsync(null);

        var prompt = Assert.Single(dialogs.Prompts);
        Assert.True(prompt.IsDestructive);
        Assert.DoesNotContain("settings", prompt.Summary);
        Assert.Contains("rename rule 'pos-only' to 'pos-and-web': Correlation: source = 'web'", prompt.Summary);
        Assert.Contains("delete rule 'refunds'", prompt.Summary);
        var rules = await connection.Client.GetRulesAsync("billing-events", "audit");
        Assert.Equal("pos-and-web", Assert.Single(rules).Name);
        Assert.Equal("web", rules[0].Correlation!.Application["source"]);
        window.Close();
    });

    [Fact]
    public Task Saving_unchanged_asks_nothing_and_invalid_input_stays_in_the_editor() => Run(async () =>
    {
        var (window, viewModel, dialogs) = await OpenDemoAsync();
        var connection = viewModel.Connections[0];
        var editor = await SubscriptionEditorViewModel.LoadAsync(connection, "billing-events", "ledger");

        Assert.True(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        Assert.Empty(dialogs.Prompts);

        editor.Rules[0].IsCorrelation = true;
        editor.Rules[0].CorrelationText = "sys.Region = \"eu\"";
        Assert.False(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        Assert.StartsWith("Rule 'paid-or-invoiced': a correlation filter can match sys.CorrelationId", editor.Error);

        editor.Rules[0].IsSql = true;
        editor.LockDuration = "00:10:00";
        Assert.False(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        Assert.Equal("Lock duration must be between 00:00:05 and 00:05:00.", editor.Error);
        Assert.Empty(dialogs.Prompts);
        window.Close();
    });

    [Fact]
    public Task A_failed_step_is_reported_and_saving_again_retries_only_what_is_left() => Run(async () =>
    {
        var (window, viewModel, dialogs) = await OpenDemoAsync();
        var client = viewModel.Connections[0].Client;
        var editor = await SubscriptionEditorViewModel.LoadAsync(viewModel.Connections[0], "billing-events", "ledger");
        await client.CreateRuleAsync("billing-events", "ledger", RuleDefinition.Sql("taken", "1=0"));

        editor.Status = "ReceiveDisabled";
        editor.AddRuleCommand.Execute(null);
        editor.SelectedRule!.Name = "taken";
        Assert.False(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        Assert.Contains("already exists", editor.Error);
        Assert.Equal("ReceiveDisabled", (await client.GetSubscriptionAsync("billing-events", "ledger")).Status);

        editor.SelectedRule.Name = "free";
        Assert.True(await editor.SaveAsync(dialogs.ConfirmOperationAsync));

        Assert.Equal("Change billing-events/ledger in Demo namespace:\n• add rule 'free': 1=1 (every message)", dialogs.Prompts[^1].Summary);
        Assert.Equal(["paid-or-invoiced", "taken", "free"], (await client.GetRulesAsync("billing-events", "ledger")).Select(r => r.Name));
        window.Close();
    });

    [Fact]
    public Task Read_only_connections_show_the_rules_but_change_nothing() => Run(async () =>
    {
        var (window, viewModel, dialogs) = await OpenDemoAsync();
        var connection = viewModel.Connections[0];
        connection.UpdateProfile(connection.Profile with { ReadOnly = true });
        viewModel.SelectedNode = connection.FindEntity("billing-events/subscriptions/ledger");

        await viewModel.EditSubscriptionCommand.ExecuteAsync(null);
        var editor = Assert.Single(dialogs.SubscriptionEditors);
        Assert.False(editor.CanEdit);
        Assert.Equal("sys.Label IN ('OrderPaid', 'InvoiceRequested')", editor.Rules[0].SqlText);

        editor.Rules[0].SqlText = "1=0";
        Assert.True(await editor.SaveAsync(dialogs.ConfirmOperationAsync));
        await viewModel.NewSubscriptionCommand.ExecuteAsync(null);
        await viewModel.DeleteSubscriptionCommand.ExecuteAsync(null);

        Assert.Empty(dialogs.Prompts);
        Assert.Single(dialogs.SubscriptionEditors);
        Assert.Equal(2, dialogs.Messages.Count(m => m.Contains("is read-only")));
        Assert.Equal("1=0", editor.Rules[0].SqlText);
        Assert.Equal("sys.Label IN ('OrderPaid', 'InvoiceRequested')", (await connection.Client.GetRulesAsync("billing-events", "ledger"))[0].SqlExpression);
        window.Close();
    });

    [Fact]
    public Task Deleting_a_subscription_warns_about_its_messages_and_closes_its_tabs() => Run(async () =>
    {
        var (window, viewModel, dialogs) = await OpenDemoAsync();
        var connection = viewModel.Connections[0];
        await OpenTabAsync(viewModel, "billing-events/subscriptions/audit", SubQueueKind.DeadLetter);
        viewModel.SelectedNode = connection.FindEntity("billing-events/subscriptions/audit");

        await viewModel.DeleteSubscriptionCommand.ExecuteAsync(null);

        var prompt = Assert.Single(dialogs.Prompts);
        Assert.True(prompt.IsDestructive);
        Assert.Contains("7 messages (0 active, 7 dead-lettered)", Assert.Single(prompt.Warnings));
        Assert.Null(connection.FindEntity("billing-events/subscriptions/audit"));
        Assert.Empty(viewModel.Tabs);
        window.Close();
    });
}
