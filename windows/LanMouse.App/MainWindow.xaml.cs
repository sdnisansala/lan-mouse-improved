using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace LanMouse.App;

public sealed partial class MainWindow : Window
{
    private enum AppearancePreference
    {
        System,
        Dark,
        Light
    }

    private const string AppearanceSettingKey = "appearancePreference";
    private readonly List<DeviceRow> _devices = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private Process? _serviceProcess;
    private StreamWriter? _writer;
    private string? _pendingFingerprint;
    private string _pendingHost = "";
    private string _pendingPosition = "right";
    private string? _lastClipboardText;
    private readonly UISettings _uiSettings;
    private readonly AppWindowTitleBar? _titleBar;
    private readonly NotificationAreaIcon? _notificationAreaIcon;
    private StartupTask? _startupTask;
    private bool _updatingStartupToggle;
    private AppearancePreference _appearancePreference = AppearancePreference.System;
    private bool _updatingAppearanceControls;
    private bool _isExiting;

    public MainWindow(bool startToTray = false)
    {
        InitializeComponent();
        LoadAppearancePreference();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LanMouseTray.ico");
        try
        {
            // Use the tray artwork for the window and taskbar icon too.
            AppWindow.SetIcon(iconPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not set the Lan Mouse window icon: {ex}");
        }
        try
        {
            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _notificationAreaIcon = new NotificationAreaIcon(
                windowHandle,
                iconPath,
                ShowFromTray,
                HideToTray,
                ExitApplication);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not create the notification area icon: {ex}");
        }
        if (startToTray && _notificationAreaIcon is not null)
            Activated += HideAfterStartupActivation;
        AppWindow.Closing += OnAppWindowClosing;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarSurface);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            _titleBar = AppWindow.TitleBar;
            TitleBarSurface.Padding = new Thickness(_titleBar.LeftInset, 0, _titleBar.RightInset, 0);
            if (_titleBar.Height > 0) TitleBarSurface.Height = _titleBar.Height;
            RootGrid.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();
            TitleBarSurface.SizeChanged += (_, _) => UpdateTitleBarLayout();
            Activated += (_, _) => DispatcherQueue.TryEnqueue(UpdateTitleBarTheme);
        }
        _uiSettings = new UISettings();
        _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
        ApplyAppearancePreference();
        Clipboard.ContentChanged += OnClipboardContentChanged;
        Closed += (_, _) =>
        {
            Clipboard.ContentChanged -= OnClipboardContentChanged;
            _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
            _notificationAreaIcon?.Dispose();
            _lifetime.Cancel();
            try { _serviceProcess?.Kill(); } catch { }
        };
        _ = LoadStartupTaskAsync();
        _ = ConnectAsync(_lifetime.Token);
    }

    private void HideAfterStartupActivation(object? sender, WindowActivatedEventArgs args)
    {
        Activated -= HideAfterStartupActivation;
        DispatcherQueue.TryEnqueue(HideToTray);
    }

    private async Task LoadStartupTaskAsync()
    {
        try
        {
            _startupTask = await StartupTask.GetAsync("LanMouseStartupTask");
            UpdateStartupTaskState(_startupTask.State);
        }
        catch (Exception ex)
        {
            StartupToggle.IsEnabled = false;
            StartupStatusText.Text = "Sign-in startup is available in the installed Windows app.";
            Debug.WriteLine($"Could not read the startup task: {ex}");
        }
    }

    private async void StartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingStartupToggle) return;

        StartupToggle.IsEnabled = false;
        try
        {
            _startupTask ??= await StartupTask.GetAsync("LanMouseStartupTask");
            if (StartupToggle.IsOn)
                UpdateStartupTaskState(await _startupTask.RequestEnableAsync());
            else
            {
                _startupTask.Disable();
                UpdateStartupTaskState(_startupTask.State);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not update the startup task: {ex}");
            try
            {
                _startupTask = await StartupTask.GetAsync("LanMouseStartupTask");
                UpdateStartupTaskState(_startupTask.State);
            }
            catch
            {
                _updatingStartupToggle = true;
                StartupToggle.IsOn = false;
                StartupToggle.IsEnabled = false;
                _updatingStartupToggle = false;
            }

            StartupStatusText.Text = "Windows could not change the sign-in startup setting.";
        }
    }

    private void UpdateStartupTaskState(StartupTaskState state)
    {
        _updatingStartupToggle = true;
        StartupToggle.IsOn = state == StartupTaskState.Enabled;
        StartupToggle.IsEnabled = state is StartupTaskState.Enabled or StartupTaskState.Disabled;
        StartupStatusText.Text = state switch
        {
            StartupTaskState.Enabled => "Lan Mouse will start in the notification area when you sign in.",
            StartupTaskState.Disabled => "Lan Mouse won't start when you sign in.",
            StartupTaskState.DisabledByUser => "Startup was turned off in Windows. Re-enable Lan Mouse in Settings > Apps > Startup.",
            StartupTaskState.DisabledByPolicy => "Startup is disabled by a Windows policy on this PC.",
            _ => "Windows did not report the sign-in startup setting."
        };
        _updatingStartupToggle = false;
    }

    private void OnSystemColorsChanged(UISettings sender, object args)
    {
        if (_appearancePreference != AppearancePreference.System) return;
        var isDark = IsColorLight(sender.GetColorValue(UIColorType.Foreground));
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_appearancePreference == AppearancePreference.System)
                ApplyTheme(isDark);
        });
    }

    private void LoadAppearancePreference()
    {
        try
        {
            var settings = ApplicationData.Current.LocalSettings.Values;
            var storedPreference = settings.TryGetValue(AppearanceSettingKey, out var value) ? value as string : null;
            if (Enum.TryParse(storedPreference, true, out AppearancePreference preference))
                _appearancePreference = preference;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not read the saved appearance preference: {ex}");
        }

        _updatingAppearanceControls = true;
        SystemThemeRadio.IsChecked = _appearancePreference == AppearancePreference.System;
        DarkThemeRadio.IsChecked = _appearancePreference == AppearancePreference.Dark;
        LightThemeRadio.IsChecked = _appearancePreference == AppearancePreference.Light;
        _updatingAppearanceControls = false;
        UpdateAppearanceStatus();
    }

    private void AppearanceRadioButton_Checked(object sender, RoutedEventArgs e)
    {
        if (_updatingAppearanceControls || sender is not RadioButton { Tag: string tag } ||
            !Enum.TryParse(tag, true, out AppearancePreference preference))
            return;

        _appearancePreference = preference;
        try
        {
            ApplicationData.Current.LocalSettings.Values[AppearanceSettingKey] = preference.ToString();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not save the appearance preference: {ex}");
        }

        UpdateAppearanceStatus();
        ApplyAppearancePreference();
    }

    private void UpdateAppearanceStatus()
    {
        AppearanceStatusText.Text = _appearancePreference switch
        {
            AppearancePreference.System => "System follows the Windows appearance setting.",
            AppearancePreference.Dark => "Dark appearance is always on.",
            AppearancePreference.Light => "Light appearance is always on.",
            _ => "System follows the Windows appearance setting."
        };
    }

    private void ApplyAppearancePreference()
    {
        var isDark = _appearancePreference switch
        {
            AppearancePreference.Dark => true,
            AppearancePreference.Light => false,
            _ => IsColorLight(_uiSettings.GetColorValue(UIColorType.Foreground))
        };
        ApplyTheme(isDark);
    }

    private void ApplyTheme(bool isDark)
    {
        RootGrid.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
        try
        {
            _notificationAreaIcon?.SetTheme(isDark);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not update the notification area icon theme: {ex}");
        }
        UpdateTitleBarTheme();
    }

    private void UpdateTitleBarTheme()
    {
        if (_titleBar is null) return;

        var isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        _titleBar.PreferredTheme = isDark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        var foreground = isDark ? Colors.White : Colors.Black;
        _titleBar.ForegroundColor = foreground;
        _titleBar.InactiveForegroundColor = foreground;
        _titleBar.ButtonForegroundColor = foreground;
        _titleBar.ButtonInactiveForegroundColor = foreground;
        _titleBar.BackgroundColor = Colors.Transparent;
        _titleBar.InactiveBackgroundColor = Colors.Transparent;
        _titleBar.ButtonBackgroundColor = Colors.Transparent;
        _titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
    }

    private void UpdateTitleBarLayout()
    {
        if (_titleBar is null) return;
        TitleBarSurface.Padding = new Thickness(_titleBar.LeftInset, 0, _titleBar.RightInset, 0);
    }

    private void ShowFromTray()
    {
        AppWindow.Show();
        Activate();
    }

    private void HideToTray() => AppWindow.Hide();

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isExiting) return;
        args.Cancel = true;
        HideToTray();
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Close();
    }

    private void AddDeviceMenu_Click(object sender, RoutedEventArgs e) => AddDevice_Click(sender, e);

    private void ExitMenu_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void SettingsMenu_Click(object sender, RoutedEventArgs e) => SettingsPanel.StartBringIntoView();

    private void HideToTrayMenu_Click(object sender, RoutedEventArgs e) => HideToTray();

    private async void OpenProjectMenu_Click(object sender, RoutedEventArgs e)
    {
        await Launcher.LaunchUriAsync(new Uri("https://github.com/sdnisansala/lan-mouse-improved"));
    }

    private async void AboutMenu_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Lan Mouse",
            Content = "Share a mouse and keyboard across computers on your local network.",
            CloseButtonText = "Close",
            XamlRoot = RootGrid.XamlRoot
        };
        await dialog.ShowAsync();
    }

    private static bool IsColorLight(Windows.UI.Color color) =>
        (5 * color.G + 2 * color.R + color.B) > (8 * 128);

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            var servicePath = Path.Combine(AppContext.BaseDirectory, "lan-mouse.exe");
            if (!File.Exists(servicePath))
            {
                SetStatus("The Lan Mouse engine is missing from this installation.");
                return;
            }

            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync("127.0.0.1", 5252, cancellationToken);
            }
            catch (SocketException)
            {
                _serviceProcess = Process.Start(new ProcessStartInfo(servicePath, "daemon")
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory,
                    CreateNoWindow = true
                });
                var connected = false;
                for (var attempt = 0; attempt < 60 && !connected; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await Task.Delay(250, cancellationToken);
                    try
                    {
                        await client.ConnectAsync("127.0.0.1", 5252, cancellationToken);
                        connected = true;
                    }
                    catch (SocketException) { }
                }
                if (!connected) throw new IOException("The input service did not start.");
            }

            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await SendAsync("Sync");
            SetStatus("Connected · listening for devices");
            AddButton.IsEnabled = true;

            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is null) break;
                using var document = JsonDocument.Parse(line);
                HandleEvent(document.RootElement);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatus($"Could not connect to the input service: {ex.Message}");
        }
    }

    private void HandleEvent(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.String) return;
        foreach (var property in root.EnumerateObject())
        {
            switch (property.Name)
            {
                case "Enumerate":
                    _devices.Clear();
                    foreach (var entry in property.Value.EnumerateArray()) AddOrUpdate(entry);
                    RenderDevices();
                    break;
                case "Created":
                    AddOrUpdate(property.Value);
                    RenderDevices();
                    if (_pendingHost.Length > 0 && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        var handle = property.Value[0].GetUInt64();
                        _ = SendAsync(new Dictionary<string, object?> { ["UpdateHostname"] = new object?[] { handle, _pendingHost } });
                        _ = SendAsync(new Dictionary<string, object?> { ["UpdatePosition"] = new object?[] { handle, _pendingPosition } });
                        _pendingHost = "";
                    }
                    break;
                case "State":
                    AddOrUpdate(property.Value);
                    RenderDevices();
                    break;
                case "Deleted":
                    var deleted = property.Value.GetUInt64();
                    _devices.RemoveAll(device => device.Id == deleted);
                    RenderDevices();
                    break;
                case "PublicKeyFingerprint":
                    FingerprintText.Text = property.Value.GetString() ?? "Fingerprint unavailable";
                    break;
                case "ConnectionAttempt":
                    _pendingFingerprint = property.Value.GetProperty("fingerprint").GetString();
                    _ = AuthorizeIncomingDeviceAsync();
                    break;
                case "Error":
                    SetStatus(property.Value.GetString() ?? "Service error");
                    break;
                case "PortChanged":
                    if (property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() > 1 && property.Value[1].ValueKind == JsonValueKind.String)
                        SetStatus($"Network port could not be changed: {property.Value[1].GetString()}");
                    break;
                case "ClipboardChanged":
                    ApplyClipboardText(property.Value.GetString());
                    break;
            }
        }
    }

    private async void OnClipboardContentChanged(object? sender, object e)
    {
        try
        {
            var content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text)) return;
            var text = await content.GetTextAsync();
            if (text == _lastClipboardText) return;
            _lastClipboardText = text;
            await SendAsync(new Dictionary<string, object?> { ["ClipboardChanged"] = text });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.WriteLine($"Clipboard sync failed: {ex}");
        }
    }

    private void ApplyClipboardText(string? text)
    {
        if (text is null || text == _lastClipboardText) return;
        _lastClipboardText = text;
        var content = new DataPackage();
        content.SetText(text);
        Clipboard.SetContent(content);
    }

    private void AddOrUpdate(JsonElement tuple)
    {
        if (tuple.ValueKind != JsonValueKind.Array || tuple.GetArrayLength() < 3) return;
        var id = tuple[0].GetUInt64();
        var config = tuple[1];
        var state = tuple[2];
        var device = _devices.FirstOrDefault(item => item.Id == id);
        if (device is null)
        {
            device = new DeviceRow { Id = id };
            _devices.Add(device);
        }
        device.Name = config.TryGetProperty("hostname", out var hostname) && hostname.ValueKind == JsonValueKind.String
            ? hostname.GetString()! : "Unnamed computer";
        device.Position = config.GetProperty("pos").GetString() ?? "right";
        device.Active = state.GetProperty("active").GetBoolean();
        device.Alive = state.GetProperty("alive").GetBoolean();
    }

    private void RenderDevices()
    {
        DeviceList.Children.Clear();
        EmptyState.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var device in _devices.OrderBy(item => item.Position))
        {
            var card = new Border
            {
                Padding = new Thickness(16),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]
            };
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var labels = new StackPanel { Spacing = 4 };
            labels.Children.Add(new TextBlock { Text = device.Name, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            labels.Children.Add(new TextBlock
            {
                Text = $"{Capitalize(device.Position)} · {(device.Alive ? "Connected" : "Waiting for connection")}",
                Style = (Style)Application.Current.Resources["SecondaryTextBlockStyle"]
            });
            row.Children.Add(labels);
            var toggle = new ToggleSwitch { IsOn = device.Active, OnContent = "Enabled", OffContent = "Disabled", VerticalAlignment = VerticalAlignment.Center };
            toggle.Toggled += (_, _) => _ = SendAsync(new Dictionary<string, object?> { ["Activate"] = new object?[] { device.Id, toggle.IsOn } });
            Grid.SetColumn(toggle, 1);
            row.Children.Add(toggle);
            var remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
            remove.Click += (_, _) => _ = SendAsync(new Dictionary<string, object?> { ["Delete"] = device.Id });
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
            card.Child = row;
            DeviceList.Children.Add(card);
        }
    }

    private void AddDevice_Click(object sender, RoutedEventArgs e)
    {
        HostNameBox.Text = "";
        ConnectionPanel.Visibility = Visibility.Visible;
        HostNameBox.Focus(FocusState.Programmatic);
    }

    private async void ConfirmAdd_Click(object sender, RoutedEventArgs e)
    {
        var host = HostNameBox.Text.Trim();
        if (host.Length == 0)
        {
            HostNameBox.PlaceholderText = "Enter a computer name or IP address";
            return;
        }
        _pendingHost = host;
        _pendingPosition = (PositionBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "right";
        ConnectionPanel.Visibility = Visibility.Collapsed;
        await SendAsync("Create");
    }

    private void CancelAdd_Click(object sender, RoutedEventArgs e) => ConnectionPanel.Visibility = Visibility.Collapsed;

    private void CopyFingerprint_Click(object sender, RoutedEventArgs e)
    {
        var data = new DataPackage();
        data.SetText(FingerprintText.Text);
        Clipboard.SetContent(data);
        SetStatus("Fingerprint copied");
    }

    private async Task AuthorizeIncomingDeviceAsync()
    {
        if (string.IsNullOrWhiteSpace(_pendingFingerprint)) return;
        var fingerprint = _pendingFingerprint;
        var nameBox = new TextBox { PlaceholderText = "Computer name", Text = "Remote computer" };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = "Only authorize a computer you recognize. Compare this fingerprint with the one shown on that computer.", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = fingerprint, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap } );
        content.Children.Add(nameBox);
        var dialog = new ContentDialog
        {
            Title = "Authorize incoming device",
            Content = content,
            PrimaryButtonText = "Authorize",
            CloseButtonText = "Ignore",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = DeviceList.XamlRoot!
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            await SendAsync(new Dictionary<string, object?> { ["AuthorizeKey"] = new object?[] { nameBox.Text.Trim(), fingerprint } });
            SetStatus("Device authorized");
        }
    }

    private Task SendAsync(object request)
    {
        return SendCoreAsync(request);
    }

    private async Task SendCoreAsync(object request)
    {
        var writer = _writer;
        if (writer is null) return;
        await _sendLock.WaitAsync(_lifetime.Token);
        try { await writer.WriteLineAsync(JsonSerializer.Serialize(request)); }
        finally { _sendLock.Release(); }
    }

    private void SetStatus(string message) => DispatcherQueue.TryEnqueue(() => StatusText.Text = message);
    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private sealed class DeviceRow
    {
        public ulong Id { get; init; }
        public string Name { get; set; } = "";
        public string Position { get; set; } = "right";
        public bool Active { get; set; }
        public bool Alive { get; set; }
    }
}
