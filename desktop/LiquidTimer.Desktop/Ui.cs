using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LiquidTimer.Desktop;

/// <summary>
/// Theme resource helpers so the UI always follows the system light/dark/accent via the
/// WPF Fluent theme resource brushes (SystemColors fallbacks only, never hardcoded palette colors).
/// </summary>
public static class Ui
{
    public const string PrimaryKey = "TextFillColorPrimaryBrush";
    public const string SecondaryKey = "TextFillColorSecondaryBrush";
    public const string AccentTextKey = "AccentTextFillColorPrimaryBrush";
    public const string CriticalKey = "SystemFillColorCriticalBrush";
    public const string SuccessKey = "SystemFillColorSuccessBrush";
    public const string CautionKey = "SystemFillColorCautionBrush";
    public const string AttentionKey = "SystemFillColorAttentionBrush";
    public const string AccentFillKey = "AccentFillColorDefaultBrush";
    public const string AccentFillSecondaryKey = "AccentFillColorSecondaryBrush";
    public const string ControlStrokeKey = "ControlStrokeColorDefaultBrush";
    public const string DisabledFillKey = "ControlFillColorDisabledBrush";
    public const string DisabledTextKey = "TextFillColorDisabledBrush";
    public const string CardFillKey = "CardBackgroundFillColorDefaultBrush";
    public const string CardFillSecondaryKey = "CardBackgroundFillColorSecondaryBrush";
    public const string CardStrokeKey = "CardStrokeColorDefaultBrush";
    public const string ControlFillKey = "ControlFillColorDefaultBrush";
    public const string SmokeFillKey = "SmokeFillColorDefaultBrush";
    public const string SolidBackgroundKey = "SolidBackgroundFillColorBaseBrush";
    public const string AccentForegroundKey = "TextOnAccentFillColorPrimaryBrush";

    public static Brush PrimaryFallback => SystemColors.WindowTextBrush;
    public static Brush SecondaryFallback => SystemColors.GrayTextBrush;
    public static Brush CriticalFallback => SystemColors.HotTrackBrush;
    public static Brush SuccessFallback => SystemColors.HighlightBrush;
    public static Brush CautionFallback => SystemColors.ControlDarkBrush;
    public static Brush AccentFallback => SystemColors.HighlightBrush;
    public static Brush CardFallback => SystemColors.WindowBrush;
    public static Brush StrokeFallback => SystemColors.ControlDarkBrush;

    public static Brush? FindBrush(string key) => Application.Current?.TryFindResource(key) as Brush;

    public static void SetBrush(DependencyObject target, DependencyProperty property, string resourceKey, Brush fallback)
    {
        if (target is FrameworkElement element && FindBrush(resourceKey) is not null)
        {
            element.SetResourceReference(property, resourceKey);
        }
        else
        {
            target.SetValue(property, fallback);
        }
    }

    public static void SetBackground(Border border, string key, Brush fallback) =>
        SetBrush(border, Border.BackgroundProperty, key, fallback);

    public static void SetForeground(TextBlock block, string key, Brush fallback) =>
        SetBrush(block, TextBlock.ForegroundProperty, key, fallback);

    public static Border Card(UIElement child, Thickness? padding = null, double cornerRadius = 12)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(cornerRadius),
            Padding = padding ?? new Thickness(16),
            Child = child,
        };
        SetBackground(border, CardFillKey, CardFallback);
        SetBrush(border, Border.BorderBrushProperty, CardStrokeKey, StrokeFallback);
        return border;
    }

    public static TextBlock Text(
        string text,
        double size = 14,
        bool bold = false,
        bool mono = false,
        string foregroundKey = PrimaryKey,
        Brush? fallback = null)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (bold)
        {
            block.FontWeight = FontWeights.SemiBold;
        }
        if (mono)
        {
            block.FontFamily = new FontFamily("Consolas");
        }
        var resolvedFallback = fallback ?? (foregroundKey == SecondaryKey ? SecondaryFallback : PrimaryFallback);
        SetForeground(block, foregroundKey, resolvedFallback);
        return block;
    }

    public enum ButtonEmphasis
    {
        Default,
        Primary,
        Danger,
    }

    public static Button Button(string content, bool accent = false)
    {
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(12, 5, 12, 5),
            MinWidth = 76,
            BorderThickness = new Thickness(1),
        };
        SetButtonEmphasis(button, accent ? ButtonEmphasis.Primary : ButtonEmphasis.Default, enabled: true);
        return button;
    }

    /// <summary>
    /// Applies a consistent button look: enabled buttons use the theme fill/foreground for the
    /// chosen emphasis; disabled buttons are dimmed with the theme disabled fill/foreground and an
    /// outline so the actionable button is unmistakable at a glance.
    /// </summary>
    public static void SetButtonEmphasis(Button button, ButtonEmphasis emphasis, bool enabled)
    {
        button.IsEnabled = enabled;
        if (!enabled)
        {
            button.Opacity = 0.5;
            SetBrush(button, Control.BackgroundProperty, DisabledFillKey, SystemColors.ControlBrush);
            SetBrush(button, Control.ForegroundProperty, DisabledTextKey, SecondaryFallback);
            SetBrush(button, Control.BorderBrushProperty, ControlStrokeKey, StrokeFallback);
            return;
        }
        button.Opacity = 1.0;
        switch (emphasis)
        {
            case ButtonEmphasis.Primary:
                SetBrush(button, Control.BackgroundProperty, AccentFillKey, AccentFallback);
                SetBrush(button, Control.ForegroundProperty, AccentForegroundKey, SystemColors.HighlightTextBrush);
                SetBrush(button, Control.BorderBrushProperty, AccentFillKey, AccentFallback);
                break;
            case ButtonEmphasis.Danger:
                SetBrush(button, Control.BackgroundProperty, CriticalKey, CriticalFallback);
                SetBrush(button, Control.ForegroundProperty, AccentForegroundKey, SystemColors.HighlightTextBrush);
                SetBrush(button, Control.BorderBrushProperty, CriticalKey, CriticalFallback);
                break;
            default:
                SetBrush(button, Control.BackgroundProperty, ControlFillKey, SystemColors.ControlBrush);
                SetBrush(button, Control.ForegroundProperty, PrimaryKey, PrimaryFallback);
                SetBrush(button, Control.BorderBrushProperty, ControlStrokeKey, StrokeFallback);
                break;
        }
    }

    public static TextBox TextBox(string? text = null, double minWidth = 160) =>
        new()
        {
            Text = text ?? string.Empty,
            MinWidth = minWidth,
            Padding = new Thickness(6, 4, 6, 4),
        };

    public static StackPanel Column(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Vertical };
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }
        return panel;
    }

    public static StackPanel Row(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var child in children)
        {
            panel.Children.Add(child);
        }
        return panel;
    }

    public static T WithMargin<T>(this T element, Thickness margin) where T : FrameworkElement
    {
        element.Margin = margin;
        return element;
    }
}

/// <summary>Small bounded integer input built on TextBox (WPF has no NumberBox).</summary>
public sealed class NumberField : StackPanel
{
    private readonly TextBox _box;
    private readonly int _min;
    private readonly int _max;
    private bool _silent;

    public Action<int>? ValueChanged { get; set; }

    public NumberField(string header, int min, int max, int value)
    {
        _min = min;
        _max = max;
        Margin = new Thickness(0, 0, 8, 0);
        Children.Add(Ui.Text(header, 12, foregroundKey: Ui.SecondaryKey));
        _box = new TextBox
        {
            Text = value.ToString(CultureInfo.InvariantCulture),
            MinWidth = 64,
            Margin = new Thickness(0, 2, 0, 0),
            Padding = new Thickness(6, 4, 6, 4),
        };
        _box.TextChanged += (_, _) =>
        {
            if (!_silent)
            {
                ValueChanged?.Invoke(Value);
            }
        };
        Children.Add(_box);
    }

    public int Value
    {
        get
        {
            if (int.TryParse(_box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return Math.Clamp(parsed, _min, _max);
            }
            return Math.Clamp(0, _min, _max);
        }
        set
        {
            _silent = true;
            _box.Text = Math.Clamp(value, _min, _max).ToString(CultureInfo.InvariantCulture);
            _silent = false;
        }
    }
}
