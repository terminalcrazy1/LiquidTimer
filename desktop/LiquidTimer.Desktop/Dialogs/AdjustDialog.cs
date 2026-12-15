using System.Windows;
using System.Windows.Controls;
using LiquidTimer.Core;

namespace LiquidTimer.Desktop.Dialogs;

/// <summary>Adjust dialog mirroring AdjustTimerSheet: adds/subtracts displayed value without resetting.</summary>
public sealed class AdjustDialog : Window
{
    private AdjustDialog(App app, Guid unitId, Window owner)
    {
        var store = app.Store;
        var unit = store.Unit(unitId);

        Owner = owner;
        Title = "Adjust Timer";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Ui.SetBrush(this, Control.BackgroundProperty, Ui.SolidBackgroundKey, SystemColors.WindowBrush);

        var root = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(20) };

        if (unit is null)
        {
            root.Children.Add(Ui.Text("Timer no longer exists.", 14));
            var close = Ui.Button("Close");
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.IsCancel = true;
            close.Margin = new Thickness(0, 16, 0, 0);
            close.Click += (_, _) => DialogResult = false;
            root.Children.Add(close);
            Content = root;
            return;
        }

        var isCountdown = unit.Kind.IsCountdown();
        var now = store.Now();
        var elapsedNow = store.Elapsed(unit, now);
        var remainingNow = unit.TargetSeconds - elapsedNow;

        root.Children.Add(Ui.Text(unit.Name, 20, bold: true).WithMargin(new Thickness(0, 0, 0, 10)));
        root.Children.Add(Ui.Text(isCountdown ? "Current remaining" : "Current elapsed", 12, foregroundKey: Ui.SecondaryKey));
        var currentValue = Ui.Text(
            TimeFormat.Clock(isCountdown ? remainingNow : elapsedNow),
            34,
            bold: true,
            mono: true,
            foregroundKey: isCountdown && remainingNow <= 0 ? Ui.CriticalKey : Ui.PrimaryKey,
            fallback: isCountdown && remainingNow <= 0 ? Ui.CriticalFallback : Ui.PrimaryFallback);
        currentValue.Margin = new Thickness(0, 2, 0, 12);
        root.Children.Add(currentValue);

        var mode = new ComboBox { Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Stretch };
        mode.Items.Add("Add");
        mode.Items.Add("Subtract");
        mode.SelectedIndex = 0;
        root.Children.Add(mode);

        var hours = new NumberField("Hours", 0, 99, 0);
        var minutes = new NumberField("Minutes", 0, 59, 0);
        var seconds = new NumberField("Seconds", 0, 59, 0);
        hours.Margin = new Thickness(0, 0, 8, 8);
        minutes.Margin = new Thickness(0, 0, 8, 8);
        seconds.Margin = new Thickness(0, 0, 0, 8);
        var fields = new StackPanel { Orientation = Orientation.Horizontal };
        fields.Children.Add(hours);
        fields.Children.Add(minutes);
        fields.Children.Add(seconds);
        root.Children.Add(fields);

        var previewStack = new StackPanel { Orientation = Orientation.Vertical };
        previewStack.Children.Add(Ui.Text("Result preview", 12, bold: true, foregroundKey: Ui.SecondaryKey));
        var previewValue = Ui.Text("0:00:00", 30, bold: true, mono: true);
        previewValue.Margin = new Thickness(0, 2, 0, 2);
        previewStack.Children.Add(previewValue);
        previewStack.Children.Add(Ui.Text(isCountdown ? "Resulting remaining" : "Resulting elapsed", 12, foregroundKey: Ui.SecondaryKey));
        var previewCard = Ui.Card(previewStack, new Thickness(14), 10);
        previewCard.Margin = new Thickness(0, 4, 0, 10);
        root.Children.Add(previewCard);

        root.Children.Add(Ui.Text(
            "Adjusts the current value without resetting; cycle start and history are unchanged. Linked group members change together. Countdowns clamp elapsed at zero, and alarms re-arm when brought back under target.",
            12,
            foregroundKey: Ui.SecondaryKey));

        double Delta() => Math.Max(0, hours.Value * 3600 + minutes.Value * 60 + seconds.Value);
        double SignedDisplayed() => mode.SelectedIndex == 1 ? -Delta() : Delta();
        double EffectiveElapsedDelta() => isCountdown ? -SignedDisplayed() : SignedDisplayed();

        var apply = Ui.Button("Apply", accent: true);
        var refreshPreview = () =>
        {
            var delta = Delta();
            if (delta > 0)
            {
                var previewElapsed = Math.Max(0, elapsedNow + (isCountdown ? -SignedDisplayed() : SignedDisplayed()));
                var preview = isCountdown ? unit.TargetSeconds - previewElapsed : previewElapsed;
                previewValue.Text = TimeFormat.Clock(preview);
                Ui.SetForeground(previewValue, isCountdown && preview <= 0 ? Ui.CriticalKey : Ui.PrimaryKey, isCountdown && preview <= 0 ? Ui.CriticalFallback : Ui.PrimaryFallback);
            }
            else
            {
                previewValue.Text = TimeFormat.Clock(isCountdown ? remainingNow : elapsedNow);
                Ui.SetForeground(previewValue, Ui.PrimaryKey, Ui.PrimaryFallback);
            }
            apply.IsEnabled = delta > 0;
        };

        hours.ValueChanged = _ => refreshPreview();
        minutes.ValueChanged = _ => refreshPreview();
        seconds.ValueChanged = _ => refreshPreview();
        mode.SelectionChanged += (_, _) => refreshPreview();
        refreshPreview();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var cancel = Ui.Button("Cancel");
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancel);
        apply.IsDefault = true;
        apply.Click += (_, _) =>
        {
            if (Delta() > 0)
            {
                store.Adjust(unitId, EffectiveElapsedDelta());
            }
            DialogResult = true;
        };
        buttons.Children.Add(apply);
        root.Children.Add(buttons);

        Content = root;
    }

    public static AdjustDialog Create(App app, Guid unitId, Window owner) =>
        new(app, unitId, owner);
}
