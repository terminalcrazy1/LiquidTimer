using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LiquidTimer.Core;

namespace LiquidTimer.Desktop.Controls;

/// <summary>One timer card mirroring the iOS TimerCardView. Values derive from timestamps.</summary>
public sealed class TimerCard : UserControl
{
    private readonly Guid _id;
    private readonly Border _border;
    private readonly TextBlock _nameText;
    private readonly TextBlock _kindBadge;
    private readonly TextBlock _linkedBadge;
    private readonly TextBlock _valueText;
    private readonly TextBlock _statusText;
    private readonly TextBlock _detailText;
    private readonly TextBlock _elapsedText;
    private readonly TextBlock _ruleText;
    private readonly CheckBox _toggle;
    private bool _updatingToggle;

    public TimerCard(TimerStore store, Guid id, Action<Guid> edit, Action<Guid> adjust)
    {
        _id = id;

        _border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18),
            Margin = new Thickness(0, 0, 0, 12),
        };
        Ui.SetBackground(_border, Ui.CardFillKey, Ui.CardFallback);
        Ui.SetBrush(_border, Border.BorderBrushProperty, Ui.CardStrokeKey, Ui.StrokeFallback);

        var root = new StackPanel { Orientation = Orientation.Vertical };

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = Orientation.Vertical };
        _nameText = Ui.Text(string.Empty, 20, bold: true);
        _nameText.TextTrimming = TextTrimming.CharacterEllipsis;
        titleStack.Children.Add(_nameText);
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        _kindBadge = Ui.Text(string.Empty, 12, bold: true, foregroundKey: Ui.AccentTextKey);
        _kindBadge.Margin = new Thickness(0, 0, 8, 0);
        _linkedBadge = Ui.Text(string.Empty, 12, bold: true, foregroundKey: Ui.SecondaryKey);
        badges.Children.Add(_kindBadge);
        badges.Children.Add(_linkedBadge);
        titleStack.Children.Add(badges);
        header.Children.Add(titleStack);

        _toggle = new CheckBox { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
        _toggle.Checked += (_, _) =>
        {
            if (!_updatingToggle)
            {
                store.SetEnabled(_id, true);
            }
        };
        _toggle.Unchecked += (_, _) =>
        {
            if (!_updatingToggle)
            {
                store.SetEnabled(_id, false);
            }
        };
        Grid.SetColumn(_toggle, 1);
        header.Children.Add(_toggle);
        root.Children.Add(header);

        _valueText = Ui.Text(string.Empty, 40, bold: true, mono: true);
        _valueText.TextTrimming = TextTrimming.CharacterEllipsis;
        _valueText.Margin = new Thickness(0, 10, 0, 4);
        root.Children.Add(_valueText);

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal };
        _statusText = Ui.Text(string.Empty, 12, bold: true);
        _statusText.Margin = new Thickness(0, 0, 10, 0);
        _detailText = Ui.Text(string.Empty, 12, foregroundKey: Ui.SecondaryKey);
        statusRow.Children.Add(_statusText);
        statusRow.Children.Add(_detailText);
        root.Children.Add(statusRow);

        _elapsedText = Ui.Text(string.Empty, 12, mono: true, foregroundKey: Ui.SecondaryKey);
        _elapsedText.Margin = new Thickness(0, 6, 0, 0);
        root.Children.Add(_elapsedText);

        _ruleText = Ui.Text(string.Empty, 12, foregroundKey: Ui.SecondaryKey);
        _ruleText.Margin = new Thickness(0, 4, 0, 0);
        root.Children.Add(_ruleText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var reset = Ui.Button("Reset");
        reset.Margin = new Thickness(0, 0, 8, 0);
        reset.Click += (_, _) => store.ManualReset(_id);
        var adjustButton = Ui.Button("Adjust");
        adjustButton.Margin = new Thickness(0, 0, 8, 0);
        adjustButton.Click += (_, _) => adjust(_id);
        var editButton = Ui.Button("Edit");
        editButton.Click += (_, _) => edit(_id);
        buttons.Children.Add(reset);
        buttons.Children.Add(adjustButton);
        buttons.Children.Add(editButton);
        root.Children.Add(buttons);

        _border.Child = root;
        Content = _border;
    }

    public void Update(TimerStore store, DateTimeOffset now)
    {
        var unit = store.Unit(_id);
        if (unit is null)
        {
            return;
        }
        _nameText.Text = unit.Name;
        _kindBadge.Text = unit.Kind.Label();
        if (unit.Kind.IsLinked() && unit.PairID is { } pairId)
        {
            var count = store.State.Units.Count(u => u.PairID == pairId);
            _linkedBadge.Text = $"Linked A-{count}";
            _linkedBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _linkedBadge.Visibility = Visibility.Collapsed;
        }

        var elapsed = store.Elapsed(unit, now);
        var remaining = unit.TargetSeconds - elapsed;
        var live = store.UnitIsLive(unit);
        var running = store.State.IsRunning;

        if (unit.Kind.IsCountdown())
        {
            _valueText.Text = TimeFormat.Clock(remaining);
            Ui.SetForeground(_valueText, remaining <= 0 ? Ui.CriticalKey : Ui.PrimaryKey, remaining <= 0 ? Ui.CriticalFallback : Ui.PrimaryFallback);
            if (remaining > 0)
            {
                _detailText.Text = $"remaining of {TimeFormat.Duration(unit.TargetSeconds)}";
                Ui.SetForeground(_detailText, Ui.SecondaryKey, Ui.SecondaryFallback);
            }
            else if (unit.IsEnabled && running)
            {
                _detailText.Text = $"over by {TimeFormat.Duration(-remaining)}";
                Ui.SetForeground(_detailText, Ui.CriticalKey, Ui.CriticalFallback);
            }
            else
            {
                _detailText.Text = $"target {TimeFormat.Duration(unit.TargetSeconds)}";
                Ui.SetForeground(_detailText, Ui.SecondaryKey, Ui.SecondaryFallback);
            }
            _elapsedText.Text = $"Elapsed {TimeFormat.Clock(elapsed)}";
            _elapsedText.Visibility = Visibility.Visible;
        }
        else
        {
            _valueText.Text = TimeFormat.Clock(elapsed);
            Ui.SetForeground(_valueText, Ui.PrimaryKey, Ui.PrimaryFallback);
            _detailText.Text = $"target {TimeFormat.Duration(unit.TargetSeconds)}";
            Ui.SetForeground(_detailText, Ui.SecondaryKey, Ui.SecondaryFallback);
            _elapsedText.Visibility = Visibility.Collapsed;
        }

        string status;
        string statusKey;
        Brush statusFallback;
        if (!unit.IsEnabled)
        {
            status = "Disabled";
            statusKey = Ui.SecondaryKey;
            statusFallback = Ui.SecondaryFallback;
        }
        else if (live)
        {
            status = "Running";
            statusKey = Ui.SuccessKey;
            statusFallback = Ui.SuccessFallback;
        }
        else if (unit.StartedAt is not null || unit.AccumulatedSeconds > 0)
        {
            status = "Paused";
            statusKey = Ui.CautionKey;
            statusFallback = Ui.CautionFallback;
        }
        else
        {
            status = "Ready";
            statusKey = Ui.AccentTextKey;
            statusFallback = Ui.AccentFallback;
        }
        _statusText.Text = status;
        Ui.SetForeground(_statusText, statusKey, statusFallback);

        _ruleText.Text = unit.ResetRule.Kind == ResetRuleKind.None
            ? "No scheduled reset"
            : $"{unit.ResetRule.ShortLabel} reset \u00B7 {unit.ResetRule.DetailLabel}";

        _updatingToggle = true;
        _toggle.IsChecked = unit.IsEnabled;
        _updatingToggle = false;

        _border.Opacity = unit.IsEnabled ? 1.0 : 0.8;
    }
}
