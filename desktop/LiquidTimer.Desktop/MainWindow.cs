using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using LiquidTimer.Desktop.Pages;
using LiquidTimer.Desktop.Services;

namespace LiquidTimer.Desktop;

public sealed class MainWindow : Window
{
    private const int WmSettingChange = 0x001A;

    private readonly App _app;
    private readonly AlarmPlayer _alarmPlayer = new();
    private readonly DispatcherTimer _tickTimer;
    private readonly ContentControl _content = new();
    private readonly Grid _alarmOverlay = new();
    private readonly TextBlock _alarmNamesText;
    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private readonly Dictionary<string, Button> _navButtons = new();
    private readonly Dictionary<string, Border> _navUnderlines = new();
    private int _tickCount;

    public MainWindow()
    {
        _app = App.Current;
        Title = "LiquidTimer";
        var icon = new BitmapImage();
        icon.BeginInit();
        icon.UriSource = new Uri("pack://application:,,,/Assets/AppIcon.ico", UriKind.Absolute);
        icon.EndInit();
        Icon = icon;
        Width = 980;
        Height = 760;
        MinWidth = 720;
        MinHeight = 540;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 32,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(-1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = true,
        });

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Caption drag strip (WindowChrome CaptionHeight=32 handles dragging + system caption buttons).
        var titleBar = new Grid();
        var titleText = Ui.Text("LiquidTimer", 12, bold: true).WithMargin(new Thickness(16, 0, 0, 0));
        titleText.HorizontalAlignment = HorizontalAlignment.Left;
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleBar.Children.Add(titleText);
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            {
                try
                {
                    DragMove();
                }
                catch
                {
                    // ignore when already released
                }
            }
        };
        Grid.SetRow(titleBar, 0);
        root.Children.Add(titleBar);

        // Navigation row.
        var nav = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 16, 0),
        };
        AddNavButton(nav, "timers", "Timers");
        AddNavButton(nav, "history", "History");
        AddNavButton(nav, "settings", "Settings");
        Grid.SetRow(nav, 1);
        root.Children.Add(nav);

        _pages["timers"] = new TimersPage();
        _pages["history"] = new HistoryPage();
        _pages["settings"] = new SettingsPage();

        Grid.SetRow(_content, 2);
        root.Children.Add(_content);

        // Alarm overlay card.
        _alarmOverlay.Background = Brushes.Transparent;
        Ui.SetBrush(_alarmOverlay, Panel.BackgroundProperty, Ui.SmokeFillKey, SystemColors.ControlBrush);
        _alarmOverlay.Visibility = Visibility.Collapsed;
        Grid.SetRowSpan(_alarmOverlay, 3);
        var alarmStack = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
        var alarmTitle = Ui.Text("Time's Up", 24, bold: true);
        alarmTitle.HorizontalAlignment = HorizontalAlignment.Center;
        alarmTitle.Margin = new Thickness(0, 0, 0, 12);
        alarmStack.Children.Add(alarmTitle);
        _alarmNamesText = Ui.Text(string.Empty, 16, bold: true);
        _alarmNamesText.TextAlignment = TextAlignment.Center;
        _alarmNamesText.HorizontalAlignment = HorizontalAlignment.Center;
        _alarmNamesText.Margin = new Thickness(0, 0, 0, 16);
        alarmStack.Children.Add(_alarmNamesText);
        var stopAlarm = Ui.Button("Stop Alarm", accent: true);
        stopAlarm.HorizontalAlignment = HorizontalAlignment.Center;
        stopAlarm.Click += (_, _) => _app.Store.DismissAlarm();
        alarmStack.Children.Add(stopAlarm);
        var alarmCard = Ui.Card(alarmStack, new Thickness(32), 16);
        alarmCard.MaxWidth = 440;
        alarmCard.HorizontalAlignment = HorizontalAlignment.Center;
        alarmCard.VerticalAlignment = VerticalAlignment.Center;
        _alarmOverlay.Children.Add(alarmCard);
        root.Children.Add(_alarmOverlay);

        Content = root;

        _app.Store.StateChanged += OnStateChanged;
        _app.Store.AlarmActivated += OnAlarmActivated;
        _app.Store.AlarmDismissed += OnAlarmDismissed;
        Activated += OnActivated;
        Deactivated += OnDeactivated;
        SourceInitialized += OnSourceInitialized;
        Closed += OnClosed;

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _tickTimer.Tick += OnTick;
        _tickTimer.Start();

        SelectPage("timers");
        UpdateAlarmOverlay();
    }

    private void AddNavButton(StackPanel nav, string key, string label)
    {
        var button = Ui.Button(label);
        button.Click += (_, _) => SelectPage(key);
        var underline = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(0, 3, 0, 0),
            Background = Brushes.Transparent,
        };
        var item = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        item.Children.Add(button);
        item.Children.Add(underline);
        _navButtons[key] = button;
        _navUnderlines[key] = underline;
        nav.Children.Add(item);
    }

    private void SelectPage(string key)
    {
        _content.Content = _pages[key];
        foreach (var (navKey, button) in _navButtons)
        {
            var active = navKey == key;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            if (active)
            {
                Ui.SetBrush(button, Control.BackgroundProperty, Ui.AccentFillKey, Ui.AccentFallback);
                Ui.SetBrush(button, Control.ForegroundProperty, Ui.AccentForegroundKey, SystemColors.HighlightTextBrush);
                Ui.SetBrush(button, Control.BorderBrushProperty, Ui.AccentFillKey, Ui.AccentFallback);
                Ui.SetBrush(_navUnderlines[navKey], Border.BackgroundProperty, Ui.AccentFillKey, Ui.AccentFallback);
            }
            else
            {
                button.Background = Brushes.Transparent;
                button.BorderBrush = Brushes.Transparent;
                Ui.SetBrush(button, Control.ForegroundProperty, Ui.SecondaryKey, Ui.SecondaryFallback);
                _navUnderlines[navKey].Background = Brushes.Transparent;
            }
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        }
        var micaApplied = Theming.Apply(this);
        if (!micaApplied)
        {
            // Fallback: solid theme background when Mica/backdrop attribute is unsupported.
            Ui.SetBrush(this, Control.BackgroundProperty, Ui.SolidBackgroundKey, SystemColors.WindowBrush);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmSettingChange)
        {
            Theming.ApplyDarkModeTo(this);
        }
        return IntPtr.Zero;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _tickCount++;
        if (_tickCount % 4 == 0)
        {
            _app.Store.Tick();
        }
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        _app.Store.HandleForeground();
        _app.Sync.SetActive(true);
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        // Persist any pending local save before deactivating so SetActive(false) flushes it.
        _app.Store.HandleBackground();
        _app.Sync.SetActive(false);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _tickTimer.Stop();
        _alarmPlayer.Stop();
    }

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.BeginInvoke(action);
        }
    }

    private void OnStateChanged()
    {
        RunOnUi(() =>
        {
            UpdateAlarmOverlay();
            if (!_app.Store.ShowAlarmOverlay && _alarmPlayer.IsPlaying)
            {
                _alarmPlayer.Stop();
            }
        });
    }

    private void OnAlarmActivated(IReadOnlyList<string> names)
    {
        RunOnUi(() =>
        {
            UpdateAlarmOverlay();
            _alarmPlayer.Start(_app.Store.State.SoundEnabled);
        });
    }

    private void OnAlarmDismissed()
    {
        RunOnUi(() =>
        {
            _alarmPlayer.Stop();
            UpdateAlarmOverlay();
        });
    }

    private void UpdateAlarmOverlay()
    {
        var show = _app.Store.ShowAlarmOverlay;
        _alarmOverlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _alarmNamesText.Text = show ? string.Join("\n", _app.Store.ActiveAlarmNames) : string.Empty;
    }
}
