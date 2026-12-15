using System.Windows;
using System.Windows.Controls;
using LiquidTimer.Core;

namespace LiquidTimer.Desktop.Pages;

public sealed class SettingsPage : UserControl
{
    private readonly CheckBox _soundToggle;
    private readonly CheckBox _syncToggle;
    private readonly TextBox _apiKeyBox;
    private readonly TextBox _databaseUrlBox;
    private readonly TextBox _syncCodeBox;
    private readonly TextBlock _statusText;
    private readonly TextBlock _storageText;
    private readonly Button _syncNowButton;
    private bool _loading = true;
    private bool _subscribed;
    private App App => App.Current;

    public SettingsPage()
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(24),
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var title = Ui.Text("Settings", 28, bold: true);
        title.Margin = new Thickness(0, 0, 0, 16);
        panel.Children.Add(title);

        // Alarm sound card.
        var soundStack = new StackPanel { Orientation = Orientation.Vertical };
        soundStack.Children.Add(Ui.Text("Alarm Sound", 18, bold: true).WithMargin(new Thickness(0, 0, 0, 10)));
        _soundToggle = new CheckBox { Content = "Loud in-app alarm" };
        _soundToggle.Checked += Sound_Toggled;
        _soundToggle.Unchecked += Sound_Toggled;
        soundStack.Children.Add(_soundToggle);
        var soundHint = Ui.Text("Loops the bundled alarm sound when a countdown reaches zero.", 12, foregroundKey: Ui.SecondaryKey);
        soundHint.Margin = new Thickness(0, 8, 0, 0);
        soundStack.Children.Add(soundHint);
        var soundCard = Ui.Card(soundStack, new Thickness(18), 12);
        soundCard.Margin = new Thickness(0, 0, 0, 16);
        panel.Children.Add(soundCard);

        // Sync card.
        var syncStack = new StackPanel { Orientation = Orientation.Vertical };
        syncStack.Children.Add(Ui.Text("Sync", 18, bold: true).WithMargin(new Thickness(0, 0, 0, 10)));
        _syncToggle = new CheckBox { Content = "Enable free sync" };
        _syncToggle.Checked += Sync_Toggled;
        _syncToggle.Unchecked += Sync_Toggled;
        syncStack.Children.Add(_syncToggle);
        var syncHint = Ui.Text("Syncs timers through Firebase Realtime Database using a pairing code.", 12, foregroundKey: Ui.SecondaryKey);
        syncHint.Margin = new Thickness(0, 8, 0, 10);
        syncStack.Children.Add(syncHint);

        AddField(syncStack, "API key", out _apiKeyBox, 260, ApiKey_TextChanged, "Firebase Web API key");
        AddField(syncStack, "Database URL", out _databaseUrlBox, 260, DatabaseUrl_TextChanged, "https://your-project.firebaseio.com");

        var codeRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var codeField = new StackPanel { Orientation = Orientation.Vertical };
        codeField.Children.Add(Ui.Text("Sync code", 12, foregroundKey: Ui.SecondaryKey));
        _syncCodeBox = Ui.TextBox(string.Empty, 160);
        _syncCodeBox.Margin = new Thickness(0, 2, 0, 0);
        _syncCodeBox.TextChanged += SyncCode_TextChanged;
        codeField.Children.Add(_syncCodeBox);
        codeRow.Children.Add(codeField);
        var generate = Ui.Button("Generate");
        generate.VerticalAlignment = VerticalAlignment.Bottom;
        generate.Margin = new Thickness(10, 0, 0, 0);
        generate.Click += Generate_Click;
        Grid.SetColumn(generate, 1);
        codeRow.Children.Add(generate);
        syncStack.Children.Add(codeRow);

        var statusRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var statusLabel = Ui.Text("Status", 13, foregroundKey: Ui.SecondaryKey);
        statusLabel.Margin = new Thickness(0, 0, 12, 0);
        statusRow.Children.Add(statusLabel);
        _statusText = Ui.Text("Sync disabled", 13, bold: true);
        _statusText.HorizontalAlignment = HorizontalAlignment.Right;
        _statusText.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(_statusText, 1);
        statusRow.Children.Add(_statusText);
        syncStack.Children.Add(statusRow);

        _syncNowButton = Ui.Button("Sync Now", accent: true);
        _syncNowButton.HorizontalAlignment = HorizontalAlignment.Left;
        _syncNowButton.Click += SyncNow_Click;
        syncStack.Children.Add(_syncNowButton);

        var syncFootnote = Ui.Text(
            "Enter the same sync code on another device to share timers. Sync uses HTTPS only; the API key and code are stored locally on this device.",
            12,
            foregroundKey: Ui.SecondaryKey);
        syncFootnote.Margin = new Thickness(0, 10, 0, 0);
        syncStack.Children.Add(syncFootnote);
        var syncCard = Ui.Card(syncStack, new Thickness(18), 12);
        syncCard.Margin = new Thickness(0, 0, 0, 16);
        panel.Children.Add(syncCard);

        // About card.
        var aboutStack = new StackPanel { Orientation = Orientation.Vertical };
        aboutStack.Children.Add(Ui.Text("About LiquidTimer", 18, bold: true).WithMargin(new Thickness(0, 0, 0, 8)));
        aboutStack.Children.Add(Ui.Text(
            "LiquidTimer tracks multiple timers on a single timeline. Elapsed and remaining values are always computed from wall-clock timestamps, so resets, pauses, and background catch-up stay accurate.",
            12,
            foregroundKey: Ui.SecondaryKey));
        _storageText = Ui.Text("0 timers \u00B7 0 history entries", 13);
        _storageText.Margin = new Thickness(0, 8, 0, 0);
        aboutStack.Children.Add(_storageText);
        var limitText = Ui.Text("History limit 1000 entries", 13, foregroundKey: Ui.SecondaryKey);
        limitText.Margin = new Thickness(0, 4, 0, 0);
        aboutStack.Children.Add(limitText);
        var versionText = Ui.Text("Version 1.0", 13, foregroundKey: Ui.SecondaryKey);
        versionText.Margin = new Thickness(0, 4, 0, 0);
        aboutStack.Children.Add(versionText);
        panel.Children.Add(Ui.Card(aboutStack, new Thickness(18), 12));

        var scroll = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Content = scroll;

        LoadConfig();

        Loaded += (_, _) =>
        {
            if (_subscribed)
            {
                return;
            }
            _subscribed = true;
            LoadConfig();
            App.Store.StateChanged += OnStoreChanged;
            App.Sync.StatusChanged += OnSyncStatusChanged;
            UpdateStatus(App.Sync.Status);
            UpdateStorage();
        };
        Unloaded += (_, _) =>
        {
            if (!_subscribed)
            {
                return;
            }
            _subscribed = false;
            App.Store.StateChanged -= OnStoreChanged;
            App.Sync.StatusChanged -= OnSyncStatusChanged;
        };
    }

    private static void AddField(StackPanel parent, string label, out TextBox box, double minWidth, TextChangedEventHandler changed, string hint)
    {
        var field = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 10) };
        field.Children.Add(Ui.Text(label, 12, foregroundKey: Ui.SecondaryKey));
        box = Ui.TextBox(string.Empty, minWidth);
        box.Margin = new Thickness(0, 2, 0, 0);
        box.ToolTip = hint;
        box.TextChanged += changed;
        field.Children.Add(box);
        parent.Children.Add(field);
    }

    private void LoadConfig()
    {
        _loading = true;
        var config = App.Sync.Config;
        _soundToggle.IsChecked = App.Store.State.SoundEnabled;
        _syncToggle.IsChecked = config.Enabled;
        _apiKeyBox.Text = config.ApiKey;
        _databaseUrlBox.Text = config.DatabaseUrl;
        _syncCodeBox.Text = config.SyncCode;
        _loading = false;
    }

    private void OnStoreChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _loading = true;
            _soundToggle.IsChecked = App.Store.State.SoundEnabled;
            _loading = false;
            UpdateStorage();
        });
    }

    private void UpdateStorage()
    {
        var state = App.Store.State;
        _storageText.Text = $"{state.Units.Count} timers \u00B7 {state.History.Count} history entries";
    }

    private void OnSyncStatusChanged(SyncStatus status)
    {
        Dispatcher.BeginInvoke(() => UpdateStatus(status));
    }

    private void UpdateStatus(SyncStatus status)
    {
        _statusText.Text = status.Message;
        var (key, fallback) = status.Kind switch
        {
            SyncStatusKind.Synced => (Ui.SuccessKey, Ui.SuccessFallback),
            SyncStatusKind.Error => (Ui.CriticalKey, Ui.CriticalFallback),
            SyncStatusKind.Syncing => (Ui.AccentTextKey, Ui.AccentFallback),
            _ => (Ui.SecondaryKey, Ui.SecondaryFallback),
        };
        Ui.SetForeground(_statusText, key, fallback);
        _syncNowButton.IsEnabled = App.Sync.Config.Enabled && status.Kind != SyncStatusKind.Syncing;
    }

    private void Sound_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        App.Store.SetSoundEnabled(_soundToggle.IsChecked == true);
    }

    private void Sync_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        App.Sync.Config.Enabled = _syncToggle.IsChecked == true;
        App.Sync.OnConfigChanged();
        UpdateStatus(App.Sync.Status);
    }

    private void ApiKey_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || App.Sync.Config.ApiKey == _apiKeyBox.Text.Trim())
        {
            return;
        }
        App.Sync.Config.ApiKey = _apiKeyBox.Text;
        App.Sync.OnConfigChanged();
    }

    private void DatabaseUrl_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || App.Sync.Config.DatabaseUrl == SyncConfig.NormalizeDatabaseUrl(_databaseUrlBox.Text))
        {
            return;
        }
        App.Sync.Config.DatabaseUrl = _databaseUrlBox.Text;
        App.Sync.OnConfigChanged();
    }

    private void SyncCode_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || App.Sync.Config.SyncCode == SyncConfig.NormalizeSyncCode(_syncCodeBox.Text))
        {
            return;
        }
        App.Sync.Config.SyncCode = _syncCodeBox.Text;
        App.Sync.OnConfigChanged();
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        var code = SyncConfig.GenerateSyncCode();
        App.Sync.Config.SyncCode = code;
        _loading = true;
        _syncCodeBox.Text = code;
        _loading = false;
        App.Sync.OnConfigChanged();
        UpdateStatus(App.Sync.Status);
    }

    private async void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        await App.Sync.SyncNowAsync();
    }
}
