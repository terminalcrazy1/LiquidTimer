using System.Windows;
using System.Windows.Controls;
using LiquidTimer.Core;
using LiquidTimer.Desktop.Dialogs;

namespace LiquidTimer.Desktop.Pages;

public sealed class HistoryPage : UserControl
{
    private readonly StackPanel _historyPanel = new() { Orientation = Orientation.Vertical };
    private readonly Button _clearButton;
    private bool _refreshQueued;
    private bool _subscribed;
    private App App => App.Current;

    public HistoryPage()
    {
        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(Ui.Text("History", 28, bold: true));
        _clearButton = Ui.Button("Clear History");
        _clearButton.HorizontalAlignment = HorizontalAlignment.Right;
        _clearButton.Click += (_, _) =>
        {
            if (Window.GetWindow(this) is not { } owner)
            {
                return;
            }
            if (ConfirmDialog.Show(owner, "Clear History", "This removes all recorded reset history. This cannot be undone.", "Clear"))
            {
                App.Store.ClearHistory();
            }
        };
        Grid.SetColumn(_clearButton, 1);
        header.Children.Add(_clearButton);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var scroll = new ScrollViewer
        {
            Content = _historyPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 12, 0),
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        Content = root;

        Loaded += (_, _) =>
        {
            if (_subscribed)
            {
                return;
            }
            _subscribed = true;
            App.Store.StateChanged += OnStateChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            if (!_subscribed)
            {
                return;
            }
            _subscribed = false;
            App.Store.StateChanged -= OnStateChanged;
        };
    }

    private void OnStateChanged()
    {
        if (_refreshQueued)
        {
            return;
        }
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _refreshQueued = false;
            Refresh();
        });
    }

    private void Refresh()
    {
        var history = App.Store.State.History;
        _clearButton.Visibility = history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _historyPanel.Children.Clear();
        if (history.Count == 0)
        {
            var empty = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            var emptyTitle = Ui.Text("No History Yet", 22, bold: true);
            emptyTitle.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Children.Add(emptyTitle);
            var hint = Ui.Text(
                "Manual and scheduled resets are recorded here with their final elapsed and remaining times.",
                14,
                foregroundKey: Ui.SecondaryKey);
            hint.Margin = new Thickness(0, 8, 0, 0);
            empty.Children.Add(hint);
            _historyPanel.Children.Add(Ui.Card(empty, new Thickness(28)));
            return;
        }

        for (var i = history.Count - 1; i >= 0; i--)
        {
            _historyPanel.Children.Add(BuildRow(history[i]));
        }
    }

    private static Border BuildRow(HistoryEntry entry)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = Ui.Text(entry.UnitName, 17, bold: true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(name);
        var isManual = entry.ResetType == ResetType.Manual;
        var badge = Ui.Text(
            entry.ResetType.Label(),
            12,
            bold: true,
            foregroundKey: isManual ? Ui.AccentTextKey : Ui.AttentionKey,
            fallback: isManual ? Ui.AccentFallback : Ui.SecondaryFallback);
        badge.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(badge, 1);
        header.Children.Add(badge);
        stack.Children.Add(header);

        var period = Ui.Text(
            $"{entry.PeriodStart.ToLocalTime():g} \u2192 {entry.PeriodEnd.ToLocalTime():g}",
            12,
            foregroundKey: Ui.SecondaryKey);
        period.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(period);

        var values = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var elapsed = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 20, 0) };
        elapsed.Children.Add(Ui.Text("Final Elapsed", 11, bold: true, foregroundKey: Ui.SecondaryKey));
        elapsed.Children.Add(Ui.Text(TimeFormat.Clock(entry.FinalElapsed), 14, bold: true, mono: true));
        var remaining = new StackPanel { Orientation = Orientation.Vertical };
        remaining.Children.Add(Ui.Text("Final Remaining", 11, bold: true, foregroundKey: Ui.SecondaryKey));
        remaining.Children.Add(Ui.Text(
            TimeFormat.Clock(entry.FinalRemaining),
            14,
            bold: true,
            mono: true,
            foregroundKey: entry.FinalRemaining < 0 ? Ui.CriticalKey : Ui.PrimaryKey,
            fallback: entry.FinalRemaining < 0 ? Ui.CriticalFallback : Ui.PrimaryFallback));
        values.Children.Add(elapsed);
        values.Children.Add(remaining);
        stack.Children.Add(values);

        var card = Ui.Card(stack, new Thickness(16), 12);
        card.Margin = new Thickness(0, 0, 0, 12);
        return card;
    }
}
