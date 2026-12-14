using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LanMouse.App;

public sealed partial class MainWindow : Window
{
    private readonly List<DeviceRow> _devices = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private Process? _serviceProcess;
    private StreamWriter? _writer;
    private string? _pendingFingerprint;
    private string _pendingHost = "";
    private string _pendingPosition = "right";
    private string? _lastClipboardText;

    public MainWindow()
    {
        InitializeComponent();
        Clipboard.ContentChanged += OnClipboardContentChanged;
        Closed += (_, _) =>
        {
            Clipboard.ContentChanged -= OnClipboardContentChanged;
            _lifetime.Cancel();
            try { _serviceProcess?.Kill(); } catch { }
        };
        _ = ConnectAsync(_lifetime.Token);
    }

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
            labels.Children.Add(new TextBlock { Text = $"{Capitalize(device.Position)} · {(device.Alive ? "Connected" : "Waiting for connection")}", Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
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
