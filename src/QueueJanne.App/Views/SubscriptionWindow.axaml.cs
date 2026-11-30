using Avalonia.Controls;
using Avalonia.Interactivity;
using QueueJanne.App.ViewModels;

namespace QueueJanne.App.Views;

/// <summary>Shows, creates and changes a subscription and its rules. Stays open when saving fails, so nothing typed is lost.</summary>
public partial class SubscriptionWindow : Window
{
    public SubscriptionWindow() => InitializeComponent();

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SubscriptionEditorViewModel editor
            && await editor.SaveAsync(prompt => new OperationDialog(prompt).ShowDialog<IReadOnlyList<bool>?>(this)))
        {
            Close();
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
