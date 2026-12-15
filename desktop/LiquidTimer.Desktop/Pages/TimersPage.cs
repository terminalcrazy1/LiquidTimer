using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LiquidTimer.Core;
using LiquidTimer.Desktop.Controls;
using LiquidTimer.Desktop.Dialogs;

namespace LiquidTimer.Desktop.Pages;

public sealed class TimersPage : UserControl
{
    private readonly Dictionary<Guid, TimerCard> _cards = new();
    private readonly DispatcherTimer _timer;
    private readonly StackPanel _cardsPanel = new() { Orientation = Orientation.Vertical };
    private readonly Button _startButton;
    private readonly Button _stopButton;
    private readonly Border _statePill;
    private readonly System.Windows.Shapes.Ellipse _stateDot;
    private readonly TextBlock _stateLabel;
    private bool _refreshQueued;
    private bool _subscribed;
    private App App => App.Current;

    public TimersPage()
    {
        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = Ui.Text("Timers", 28, bold: true);
        header.Children.Add(title);
        var addButton = Ui.Button("Add Timer", accent: true);
        addButton.HorizontalAlignment = HorizontalAlignment.Right;
        addButton.Click += (_, _) => ShowEditor(null);
        Grid.SetColumn(addButton, 1);
        header.Children.Add(addButton);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var scroll = new ScrollViewer
        {
            Content = _cardsPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 12, 0),
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 0),
        };
        _startButton = Ui.Button("Start");
        _startButton.MinWidth = 140;
        _startButton.Margin = new Thickness(0, 0, 12, 0);
        _startButton.Click += (_, _) => App.Store.Start();
        _stopButton = Ui.Button("Stop");
        _stopButton.MinWidth = 140;
        _stopButton.Click += (_, _) => App.Store.Stop();

        _stateDot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        _stateLabel = Ui.Text("Stopped", 13, bold: true, foregroundKey: Ui.SecondaryKey);
        _stateLabel.Margin = new Thickness(6, 0, 0, 0);
        var pillContent = Ui.Row(_stateDot, _stateLabel);
        _statePill = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = pillContent,
        };
        Ui.SetBackground(_statePill, Ui.CardFillSecondaryKey, SystemColors.ControlBrush);
        Ui.SetBrush(_statePill, Border.BorderBrushProperty, Ui.ControlStrokeKey, Ui.StrokeFallback);

        footer.Children.Add(_statePill);
        footer.Children.Add(_startButton);
        footer.Children.Add(_stopButton);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) =>
        {
            var now = App.Store.Now();
            foreach (var card in _cards.Values)
            {
                card.Update(App.Store, now);
            }
            UpdateGlobalButtons();
        };

        Loaded += (_, _) =>
        {
            if (_subscribed)
            {
                return;
            }
            _subscribed = true;
            App.Store.StateChanged += OnStateChanged;
            _timer.Start();
            RefreshCards();
        };
        Unloaded += (_, _) =>
        {
            if (!_subscribed)
            {
                return;
            }
            _subscribed = false;
            App.Store.StateChanged -= OnStateChanged;
            _timer.Stop();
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
            RefreshCards();
        });
    }

    private void RefreshCards()
    {
        var store = App.Store;
        var units = store.State.Units;
        var ids = units.Select(u => u.Id).ToHashSet();
        if (_cards.Keys.Count != ids.Count || !_cards.Keys.All(ids.Contains))
        {
            RebuildCards();
        }
        else
        {
            var now = store.Now();
            foreach (var card in _cards.Values)
            {
                card.Update(store, now);
            }
        }
        UpdateGlobalButtons();
    }

    private void RebuildCards()
    {
        _cardsPanel.Children.Clear();
        _cards.Clear();
        var store = App.Store;
        if (store.State.Units.Count == 0)
        {
            var empty = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            var emptyTitle = Ui.Text("No Timers Yet", 22, bold: true);
            emptyTitle.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Children.Add(emptyTitle);
            var emptyHint = Ui.Text("Tap Add Timer to create a standalone timer or a linked group.", 14, foregroundKey: Ui.SecondaryKey);
            emptyHint.Margin = new Thickness(0, 8, 0, 0);
            empty.Children.Add(emptyHint);
            _cardsPanel.Children.Add(Ui.Card(empty, new Thickness(28)));
            return;
        }
        var now = store.Now();
        foreach (var unit in store.State.Units)
        {
            var card = new TimerCard(store, unit.Id, EditUnit, AdjustUnit);
            card.Update(store, now);
            _cards[unit.Id] = card;
            _cardsPanel.Children.Add(card);
        }
    }

    private void UpdateGlobalButtons()
    {
        var running = App.Store.State.IsRunning;
        Ui.SetButtonEmphasis(_startButton, Ui.ButtonEmphasis.Primary, enabled: !running);
        Ui.SetButtonEmphasis(_stopButton, Ui.ButtonEmphasis.Danger, enabled: running);

        _stateLabel.Text = running ? "Running" : "Stopped";
        Ui.SetForeground(_stateLabel, running ? Ui.SuccessKey : Ui.SecondaryKey, running ? Ui.SuccessFallback : Ui.SecondaryFallback);
        if (running)
        {
            Ui.SetBrush(_stateDot, System.Windows.Shapes.Shape.FillProperty, Ui.SuccessKey, Ui.SuccessFallback);
            Ui.SetBrush(_statePill, Border.BorderBrushProperty, Ui.SuccessKey, Ui.SuccessFallback);
        }
        else
        {
            Ui.SetBrush(_stateDot, System.Windows.Shapes.Shape.FillProperty, Ui.SecondaryKey, Ui.SecondaryFallback);
            Ui.SetBrush(_statePill, Border.BorderBrushProperty, Ui.ControlStrokeKey, Ui.StrokeFallback);
        }
    }

    private void EditUnit(Guid id) => ShowEditor(id);

    private void AdjustUnit(Guid id)
    {
        if (Window.GetWindow(this) is not { } owner)
        {
            return;
        }
        var dialog = AdjustDialog.Create(App, id, owner);
        dialog.ShowDialog();
    }

    private void ShowEditor(Guid? unitId)
    {
        if (Window.GetWindow(this) is not { } owner)
        {
            return;
        }
        var dialog = TimerEditorDialog.Create(App, unitId, owner);
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        if (!dialog.DeleteRequested || unitId is not { } targetId)
        {
            return;
        }
        var unit = App.Store.Unit(targetId);
        var isLinked = unit is not null && unit.PairID is not null;
        var groupSize = unit is null ? 0 : App.Store.GroupMembers(unit).Count;
        var message = isLinked
            ? $"This removes all {groupSize} linked timers and their pending alarms."
            : "This removes the timer and its pending alarms.";
        if (ConfirmDialog.Show(owner, isLinked ? "Delete Linked Group" : "Delete Timer", message, "Delete"))
        {
            App.Store.DeleteUnit(targetId);
        }
    }
}
