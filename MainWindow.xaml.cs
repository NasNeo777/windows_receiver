using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Documents;
using Ant.MobileCamera.Receiver.Models;
using Ant.MobileCamera.Receiver.Protocol;
using Ant.MobileCamera.Receiver.Services;
using SIPSorcery.Net;

namespace Ant.MobileCamera.Receiver;

public partial class MainWindow : Window
{
    private TrayService? _tray;
    private bool _exitRequested;
    private bool _cleanupComplete;
    private bool _isExiting;
    private bool _cameraChangeInProgress;
    private volatile bool _previewVisible = true;
    private readonly DispatcherTimer _diagnosticsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _saveFeedbackTimer = new() { Interval = TimeSpan.FromSeconds(2.4) };
    private long _renderedFrames;
    private long _previousDecoded;
    private long _previousEncoded;
    private long _previousRendered;
    private long _previousSampleTime = System.Diagnostics.Stopwatch.GetTimestamp();
    private double _publishMilliseconds;
    private string? _frameProcessingError;
    private readonly DateTime _diagnosticSessionStarted = DateTime.UtcNow;
    private bool _phoneStatsSupported;
    private bool _phoneStatsBusy;
    private int _diagnosticTicks;
    private long _phoneStatsGeneration;
    private string _phoneStatsJson = "未取得手机统计";
    private readonly DeviceDiscoveryService _discovery = new();
    private readonly ControlClient _control = new();
    private readonly WebRtcReceiverService _receiver = new();
    private readonly SharedFrameWriter? _sharedFrames = App.IsPrimaryInstance ? new() : null;
    private readonly VirtualCameraService _virtualCamera = new();
    private readonly VirtualCameraInstallerService _virtualCameraInstaller = new();
    private readonly CaptureSaveService _captureSave = new();
    private readonly CameraOutputConfigWriter _cameraOutputConfig = new();
    private readonly HotkeyService _hotkeys = new();
    private readonly Dictionary<string, DiscoveredDevice> _byId = [];
    private VideoFrame? _latestFrame;
    private VideoFrame? _lastFrame;
    private WriteableBitmap? _previewBitmap;
    private int _renderScheduled;
    private string _orientation = "portrait";
    private int _lastCaptureWidth;
    private int _lastCaptureHeight;
    private int _cameraOutputWidth;
    private int _cameraOutputHeight;

    public ObservableCollection<DiscoveredDevice> Devices { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        var version = typeof(MainWindow).Assembly.GetName().Version;
        AppVersionText.Text = version is null ? "" : $"v{version.Major}.{version.Minor}.{version.Build}";
        _receiver.FrameProcessingFailed += (_, error) =>
            Volatile.Write(ref _frameProcessingError, error.Message);
        _diagnosticsTimer.Tick += (_, _) => UpdateDiagnostics();
        _diagnosticsTimer.Start();
        _saveFeedbackTimer.Tick += (_, _) =>
        {
            _saveFeedbackTimer.Stop();
            SaveFeedback.Visibility = Visibility.Collapsed;
        };
        _tray = new TrayService(
            () => Dispatcher.Invoke(() => { Show(); WindowState = WindowState.Normal; Activate(); }),
            () => Dispatcher.Invoke(Hide),
            () => Dispatcher.Invoke(() => { _exitRequested = true; Close(); }));
        Activated += (_, _) => UpdateHotkeyRegistration();
        Deactivated += (_, _) => _hotkeys.UnregisterAll();
        StateChanged += (_, _) => UpdateHotkeyRegistration();
        IsVisibleChanged += (_, _) =>
        {
            _previewVisible = IsVisible;
            UpdateHotkeyRegistration();
            if (IsVisible && _lastFrame is not null)
            {
                Interlocked.Exchange(ref _latestFrame, _lastFrame);
                if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
                    Dispatcher.BeginInvoke(RenderLatestFrame, DispatcherPriority.Render);
            }
        };
        DataContext = this;
        _discovery.DeviceSeen += Discovery_DeviceSeen;
        _discovery.DiscoveryFailed += Discovery_DiscoveryFailed;
        _discovery.DiscoveryActivity += Discovery_DiscoveryActivity;
        _receiver.FrameReady += Receiver_FrameReady;
        _control.EventReceived += ControlClient_EventReceived;
        _receiver.ConnectionStateChanged += (_, state) =>
            Dispatcher.BeginInvoke(() => OnVideoConnectionStateChanged(state));
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Start only after WPF has entered its dispatcher loop. VPN/Tailscale
        // replies can arrive immediately; starting in the constructor made a
        // synchronous UI callback race the window's initialization.
        var discoverySettings = _captureSave.Load();
        _discovery.SetAdditionalTargets(discoverySettings.DiscoveryTargets, out _);
        _discovery.SetSelectedSubnets(discoverySettings.SelectedDiscoverySubnets);
        _discovery.Start();
        UpdateVirtualCameraInstallState();
        ApplySettingsToUi();
        UpdateHotkeyRegistration();
        if (!App.IsPrimaryInstance)
        {
            VirtualCameraStatus.Text = "预览实例";
            VirtualCameraOutputText.Text = "HALCON 由首个实例发布";
            InstallVirtualCameraButton.IsEnabled = UninstallVirtualCameraButton.IsEnabled = false;
            return;
        }
        if (!_virtualCameraInstaller.IsInstalled) return;
        try
        {
            await Task.Run(_virtualCamera.Start);
            OperationStatus.Text = "虚拟相机已就绪 · 等待手机连接";
            VirtualCameraStatus.Text = "已安装 · 运行中";
        }
        catch (Exception error)
        {
            OperationStatus.Text = $"虚拟相机启动失败 · {error.Message}";
            VirtualCameraStatus.Text = "已安装 · 启动失败";
        }
    }

    private async void InstallVirtualCamera_Click(object sender, RoutedEventArgs e)
    {
        await RunVirtualCameraSetupAsync(async () =>
        {
            VirtualCameraStatus.Text = "等待管理员授权…";
            await _virtualCameraInstaller.InstallAsync();
            await Task.Run(_virtualCamera.Start);
            VirtualCameraStatus.Text = "已安装 · 运行中";
            OperationStatus.Text = "虚拟相机安装完成，HALCON 可通过 MediaFoundation 枚举。";
        });
    }

    private async void UninstallVirtualCamera_Click(object sender, RoutedEventArgs e)
    {
        await RunVirtualCameraSetupAsync(async () =>
        {
            VirtualCameraStatus.Text = "正在停止并卸载…";
            await Task.Run(_virtualCamera.Dispose);
            await _virtualCameraInstaller.UninstallAsync();
            VirtualCameraStatus.Text = "未安装";
            // The media source is hosted inside this app, so the DLL stays
            // mapped while it runs and cannot be deleted right away. The
            // device is unregistered either way; only the files remain.
            if (_virtualCameraInstaller.IsPayloadPresent)
            {
                OperationStatus.Text =
                    "虚拟相机已注销。程序仍在运行，残留文件将在下次重启 Windows 时自动删除。";
            }
            else
            {
                OperationStatus.Text = "虚拟相机已卸载。";
            }
        });
    }

    private async Task RunVirtualCameraSetupAsync(Func<Task> operation)
    {
        InstallVirtualCameraButton.IsEnabled = false;
        UninstallVirtualCameraButton.IsEnabled = false;
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            OperationStatus.Text = $"虚拟相机操作失败：{error.Message}";
            MessageBox.Show(this, error.ToString(), "虚拟相机操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            UpdateVirtualCameraInstallState();
        }
    }

    private void UpdateVirtualCameraInstallState()
    {
        var installed = _virtualCameraInstaller.IsInstalled;
        if (installed)
        {
            VirtualCameraStatus.Text = "已安装";
        }
        else if (_virtualCameraInstaller.IsPayloadPresent)
        {
            // Unregistered, but the files are still there because this app
            // is holding the media source open.
            VirtualCameraStatus.Text = "已注销 · 残留文件待清理";
        }
        else
        {
            VirtualCameraStatus.Text = "未安装";
        }
        InstallVirtualCameraButton.IsEnabled = !installed;
        UninstallVirtualCameraButton.IsEnabled = installed;
    }

    private void Discovery_DeviceSeen(object? sender, DiscoveredDevice incoming)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_byId.TryGetValue(incoming.Id, out var existing))
            {
                existing = Devices.FirstOrDefault(device => device.Address == incoming.Address);
                if (existing is null)
                {
                    _byId.Add(incoming.Id, incoming);
                    Devices.Add(incoming);
                }
                else
                {
                    // A TCP health fallback and a later UDP response describe
                    // the same phone. Alias the stronger identity instead of
                    // showing a duplicate row.
                    _byId[incoming.Id] = existing;
                    UpdateDiscoveredDevice(existing, incoming);
                }
            }
            else
            {
                UpdateDiscoveredDevice(existing, incoming);
            }
            DiscoveryStatus.Text = $"已发现 {Devices.Count} 台设备";
        });
    }

    private void Discovery_DiscoveryFailed(object? sender, Exception error)
    {
        Dispatcher.BeginInvoke(() =>
            DiscoveryStatus.Text = $"扫描异常：{error.Message}");
    }

    private void Discovery_DiscoveryActivity(object? sender, string status)
    {
        Dispatcher.BeginInvoke(() => DiscoveryStatus.Text = status);
    }

    private void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        _discovery.Rescan();
    }

    private void DiscoverySubnetsButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = _captureSave.Load();
        var dialog = new DiscoverySettingsDialog(settings) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var updated = settings with
        {
            DiscoveryTargets = dialog.DiscoveryTargets,
            SelectedDiscoverySubnets = dialog.SelectedDiscoverySubnets,
        };
        _captureSave.Save(updated);
        _discovery.SetAdditionalTargets(updated.DiscoveryTargets, out _);
        _discovery.SetSelectedSubnets(updated.SelectedDiscoverySubnets);
        _discovery.Rescan();
    }

    private static void UpdateDiscoveredDevice(DiscoveredDevice existing, DiscoveredDevice incoming)
    {
        // Do not replace a real UDP identity with the generic health-probe
        // label, but allow the real identity to upgrade a fallback row.
        if (!incoming.Id.StartsWith("endpoint:", StringComparison.Ordinal) ||
            existing.Id.StartsWith("endpoint:", StringComparison.Ordinal))
        {
            existing.Name = incoming.Name;
            existing.Platform = incoming.Platform;
            existing.Capabilities = incoming.Capabilities;
        }
        existing.Address = incoming.Address;
        existing.ControlPort = incoming.ControlPort;
        existing.LastSeen = incoming.LastSeen;
        existing.IsOnline = true;
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not DiscoveredDevice device)
        {
            OperationStatus.Text = "请先选择一台设备。";
            return;
        }
        await RunOperationAsync(async () =>
        {
            OperationStatus.Text = $"正在连接 {device.Name}…";
            await _control.ConnectAsync(device.Address, device.ControlPort);
            var response = await _control.SendAsync(CommandTypes.Capabilities);
            EnsureSuccess(response);
            ApplyResolutionButtons(response.Payload);
            OperationStatus.Text = $"已连接 {device.Name}，正在建立视频…";
            await StartVideoAsync();
            UpdateConnectionState(true);
        });
    }

    /// <summary>
    /// Ends the video session and the control connection. The phone keeps
    /// running, it simply stops sending frames, and connecting again later
    /// starts a fresh session.
    /// </summary>
    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync(async () =>
        {
            OperationStatus.Text = "正在断开连接…";
            await DisconnectAsync();
            OperationStatus.Text = "已断开连接";
        });
    }

    private async Task DisconnectAsync()
    {
        _phoneStatsGeneration++;
        _phoneStatsSupported = false;
        _phoneStatsJson = "未连接手机";
        PhoneDiagnosticsStatus.Text = "手机统计：未连接";
        PhoneSummaryText.Text = "手机统计：未连接";
        UpdateBatteryStatus(null, null);
        // Ask the phone to stop streaming first so it releases the camera.
        if (_control.IsConnected)
        {
            try
            {
                await _control.SendAsync(CommandTypes.StopStream, new { });
            }
            catch (Exception)
            {
                // The phone may already be gone; the local teardown still runs.
            }
        }

        await _receiver.StopAsync();
        await _control.DisconnectAsync();

        Interlocked.Exchange(ref _latestFrame, null);
        _previewBitmap = null;
        PreviewImage.Source = null;
        EmptyPreview.Visibility = Visibility.Visible;
        CaptureResolutionText.Text = "采集 —";
        PreviewResolutionText.Text = "预览 —";
        _sharedFrames?.Clear();
        ClearVirtualCameraNotice();
        UpdateConnectionState(false);
    }

    private void UpdateConnectionState(bool connected)
    {
        ConnectButton.IsEnabled = !connected;
        DisconnectButton.IsEnabled = connected;
    }

    /// <summary>
    /// Reflects the video session state in the interface. A dropped session
    /// leaves the phone control connection open, so the user can retry the
    /// video without reconnecting from scratch.
    /// </summary>
    private void OnVideoConnectionStateChanged(RTCPeerConnectionState state)
    {
        OperationStatus.Text = $"视频连接：{state}";
        if (state is RTCPeerConnectionState.failed
            or RTCPeerConnectionState.disconnected
            or RTCPeerConnectionState.closed)
        {
            EmptyPreview.Visibility = Visibility.Visible;
            CaptureResolutionText.Text = "采集 —";
            PreviewResolutionText.Text = "预览 —";
        }
    }

    private async void CommandButton_Click(object sender, RoutedEventArgs e)
    {
        var command = (sender as Button)?.Tag as string;
        if (command == "capabilities")
        {
            await SendAndReportAsync(CommandTypes.Capabilities);
            return;
        }
        if (command == "capture") await CaptureAsync();
    }

    private async void SwitchCamera_Click(object sender, RoutedEventArgs e)
    {
        var lens = (sender as Button)?.Tag as string ?? "back";
        await SendAndReportAsync(CommandTypes.SwitchCamera, new { lens });
    }

    private async void MacroLensButton_Click(object sender, RoutedEventArgs e)
    {
        await RunCameraChangeAsync(async () =>
        {
            OperationStatus.Text = "正在切换微距镜头并锁定焦点…";
            var previousFrames = _receiver.DecodedFrames;
            var response = await _control.SendAsync(CommandTypes.SetMacro, new { enabled = true });
            EnsureSuccess(response);
            ApplyResolutionButtons(response.Payload);
            await ResumeVideoAfterChangeAsync(response.Payload, previousFrames);
            OperationStatus.Text = "微距镜头已启用 · 对焦与曝光已锁定";
        });
    }

    private async void RefocusAndLock_Click(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync(async () =>
        {
            OperationStatus.Text = "正在以画面中心自动对焦和测光…";
            var response = await _control.SendAsync(CommandTypes.RefocusAndLock);
            EnsureSuccess(response);
            var focusLocked = response.Payload.TryGetProperty("focusLocked", out var focus) &&
                              focus.ValueKind == JsonValueKind.True;
            var exposureLocked = response.Payload.TryGetProperty("exposureLocked", out var exposure) &&
                                 exposure.ValueKind == JsonValueKind.True;
            OperationStatus.Text = focusLocked && exposureLocked
                ? "对焦与曝光已锁定 · 现在可进行标定或测量"
                : focusLocked
                    ? "对焦已锁定；当前设备未能锁定曝光"
                    : exposureLocked
                        ? "曝光已锁定；当前镜头未能锁定对焦"
                        : "当前镜头未能锁定对焦或曝光";
        });
    }

    private async void ResolutionButton_Click(object sender, RoutedEventArgs e)
    {
        var preset = (sender as Button)?.Tag as string ?? "1080p";
        await RunCameraChangeAsync(async () =>
        {
            OperationStatus.Text = "正在切换分辨率…";
            var previousFrames = _receiver.DecodedFrames;
            var response = await _control.SendAsync(CommandTypes.SetResolution, new { preset });
            EnsureSuccess(response);
            ApplyResolutionButtons(response.Payload);
            await ResumeVideoAfterChangeAsync(response.Payload, previousFrames);
            OperationStatus.Text = "分辨率已切换 · HALCON 需重新打开采集句柄才能看到新尺寸";
        });
    }

    /// <summary>
    /// Builds the resolution buttons from the presets the phone reports, so a
    /// new preset on the phone shows up here without touching this program.
    ///
    /// Every button shows the level and the exact pixel size the phone will
    /// really capture, because the level alone does not tell how big the
    /// picture is. The buttons wrap when there are more of them than fit.
    /// </summary>
    private void ApplyResolutionButtons(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return;
        _phoneStatsSupported = payload.TryGetProperty("supportsStreamStats", out var statsSupport) && statsSupport.ValueKind == JsonValueKind.True;
        var supportsMacro = payload.TryGetProperty("supportsMacro", out var macroSupport) && macroSupport.ValueKind == JsonValueKind.True;
        var activeLens = payload.TryGetProperty("activeLens", out var activeLensElement) ? activeLensElement.GetString() : null;
        var activeOptics = payload.TryGetProperty("activeOpticsMode", out var activeOpticsElement) ? activeOpticsElement.GetString() : "normal";
        MacroLensButton.IsEnabled = supportsMacro;
        MacroLensButton.ToolTip = supportsMacro
            ? "切换到支持自动对焦的超广角微距镜头，并在稳定后锁定焦点与曝光"
            : "当前手机没有支持自动对焦的超广角微距镜头";
        MacroLensButton.Style = (Style)FindResource(activeOptics == "macro" ? "AccentButton" : "QuietButton");
        BackLensButton.Style = (Style)FindResource(activeOptics != "macro" && activeLens == "back" ? "AccentButton" : "QuietButton");
        FrontLensButton.Style = (Style)FindResource(activeLens == "front" ? "AccentButton" : "QuietButton");
        if (!_phoneStatsSupported)
        {
            PhoneDiagnosticsStatus.Text = "手机统计：手机端版本不支持，请更新手机端";
            PhoneSummaryText.Text = "手机端暂不支持统计";
        }
        if (!payload.TryGetProperty("resolutionPresets", out var presetsElement) ||
            presetsElement.ValueKind != JsonValueKind.Array) return;

        var presets = presetsElement.EnumerateArray()
            .Select(item => item.GetString())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();
        if (presets.Count == 0) return;

        var active = payload.TryGetProperty("activeResolution", out var activeElement)
            ? activeElement.GetString()
            : null;

        // The exact sizes let a button show what the phone really captures.
        var sizes = new Dictionary<string, (int Width, int Height)>();
        if (payload.TryGetProperty("resolutionSizes", out var sizesElement) &&
            sizesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in sizesElement.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object) continue;
                var width = item.Value.TryGetProperty("width", out var widthElement)
                    ? widthElement.GetInt32()
                    : 0;
                var height = item.Value.TryGetProperty("height", out var heightElement)
                    ? heightElement.GetInt32()
                    : 0;
                if (width > 0 && height > 0) sizes[item.Name] = (width, height);
            }
        }

        ResolutionPanel.Children.Clear();
        for (var i = 0; i < presets.Count; i++)
        {
            var preset = presets[i];
            var button = new Button
            {
                Tag = preset,
                MinWidth = 76,
                Padding = new Thickness(11, 6, 11, 6),
            };

            // The level is the strong line, the exact size the quiet one.
            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = preset,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            if (sizes.TryGetValue(preset, out var size))
            {
                content.Children.Add(new TextBlock
                {
                    Text = $"{size.Width}×{size.Height}",
                    FontSize = 10,
                    Opacity = 0.72,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
            }
            button.Content = content;

            button.Click += ResolutionButton_Click;
            if (i > 0) button.Margin = new Thickness(6, 4, 0, 4);
            button.Style = (Style)FindResource(preset == active ? "AccentButton" : "QuietButton");
            ResolutionPanel.Children.Add(button);
        }
    }

    private async void FlashButton_Click(object sender, RoutedEventArgs e)
    {
        var mode = (sender as Button)?.Tag as string ?? "off";
        await SendAndReportAsync(CommandTypes.SetFlash, new { mode });
    }

    private async void OrientationButton_Click(object sender, RoutedEventArgs e)
    {
        var orientation = (sender as Button)?.Tag as string ?? "portrait";
        await RunCameraChangeAsync(async () =>
        {
            OperationStatus.Text = "正在切换画面方向…";
            var previousFrames = _receiver.DecodedFrames;
            var response = await _control.SendAsync(CommandTypes.SetOrientation, new { orientation });
            EnsureSuccess(response);
            _orientation = orientation;
            UpdateOrientationButtons();
            await ResumeVideoAfterChangeAsync(response.Payload, previousFrames);
            OperationStatus.Text = "方向已切换 · HALCON 需重新打开采集句柄才能看到新尺寸";
        });
    }

    private async void SaveFrameButton_Click(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync(async () =>
        {
            var frame = Volatile.Read(ref _lastFrame);
            if (frame is null) throw new InvalidOperationException("还没有收到画面。 ");
            var path = await Task.Run(() => _captureSave.SaveFrame(frame));
            ShowSaveFeedback(path, frame.Width, frame.Height);
        });
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(_captureSave.Load()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _captureSave.Save(dialog.Result);
        _discovery.SetAdditionalTargets(dialog.Result.DiscoveryTargets, out _);
        _discovery.SetSelectedSubnets(dialog.Result.SelectedDiscoverySubnets);
        _discovery.Rescan();
        ApplySettingsToUi();
        UpdateHotkeyRegistration();
    }

    private void ApplySettingsToUi()
    {
        var settings = _captureSave.Load();
        CaptureDirectoryText.Text = settings.CaptureDirectory;
        PreferGpuDecodingCheckBox.IsChecked = settings.PreferGpuDecoding;
        SaveHotkeyText.Text = settings.SaveHotkey;
        OrientationHotkeyText.Text = settings.ToggleOrientationHotkey;
    }

    private void UpdateHotkeyRegistration()
    {
        _hotkeys.UnregisterAll();
        if (!App.IsPrimaryInstance || !IsVisible || !IsActive || WindowState == WindowState.Minimized) return;
        var settings = _captureSave.Load();
        try
        {
            _hotkeys.Register(settings.SaveHotkey, () => Dispatcher.BeginInvoke(SaveLatestFrame));
            _hotkeys.Register(settings.ToggleOrientationHotkey, () => Dispatcher.BeginInvoke(ToggleOrientationAsync));
        }
        catch (Exception error)
        {
            OperationStatus.Text = $"快捷键注册失败：{error.Message}";
        }
    }

    private void SaveLatestFrame()
    {
        var frame = Volatile.Read(ref _lastFrame);
        if (frame is null)
        {
            OperationStatus.Text = "还没有收到画面，无法保存。";
            return;
        }
        try
        {
            var path = _captureSave.SaveFrame(frame);
            ShowSaveFeedback(path, frame.Width, frame.Height);
        }
        catch (Exception error)
        {
            OperationStatus.Text = $"保存失败：{error.Message}";
        }
    }

    /// <summary>
    /// Handles the events the phone pushes over the control socket. The phone
    /// has no way to reach the receiver's window directly, so a request to
    /// save the current frame arrives this way.
    /// </summary>
    private async void ControlClient_EventReceived(object? sender, ControlEvent received)
    {
        if (received.Name != EventNames.SaveFrame) return;

        var frame = Volatile.Read(ref _lastFrame);
        if (frame is null)
        {
            const string message = "还没有收到画面，无法保存。";
            await Dispatcher.InvokeAsync(() => OperationStatus.Text = message);
            await _control.SendEventAckAsync(received.Name, false, message, received.RequestId);
            return;
        }

        string path;
        try
        {
            path = await Task.Run(() => _captureSave.SaveFrame(frame));
        }
        catch (Exception error)
        {
            var message = $"保存失败：{error.Message}";
            await Dispatcher.InvokeAsync(() => OperationStatus.Text = message);
            await _control.SendEventAckAsync(received.Name, false, message, received.RequestId);
            return;
        }

        await Dispatcher.InvokeAsync(() => ShowSaveFeedback(path, frame.Width, frame.Height));
        await _control.SendEventAckAsync(received.Name, true, path, received.RequestId);
    }

    /// <summary>Plays Windows save feedback and keeps a visible confirmation over the preview.</summary>
    private void ShowSaveFeedback(string path, int? width = null, int? height = null)
    {
        var dimensions = width > 0 && height > 0 ? $" · {width}×{height}" : "";
        SaveFeedbackText.Text = $"已保存{dimensions} · {Path.GetFileName(path)}";
        SaveFeedback.Visibility = Visibility.Visible;
        _saveFeedbackTimer.Stop();
        _saveFeedbackTimer.Start();
        System.Media.SystemSounds.Asterisk.Play();
        OperationStatus.Text = $"画面已保存{dimensions}：{path}";
    }

    private async void ToggleOrientationAsync()
    {
        var next = _orientation == "portrait" ? "landscape" : "portrait";
        await RunCameraChangeAsync(async () =>
        {
            var previousFrames = _receiver.DecodedFrames;
            var response = await _control.SendAsync(CommandTypes.SetOrientation, new { orientation = next });
            EnsureSuccess(response);
            _orientation = next;
            UpdateOrientationButtons();
            await ResumeVideoAfterChangeAsync(response.Payload, previousFrames);
            OperationStatus.Text = "方向已切换 · HALCON 需重新打开采集句柄才能看到新尺寸";
        });
    }

    private void UpdateOrientationButtons()
    {
        PortraitOrientationButton.Style = _orientation == "portrait"
            ? (Style)FindResource("AccentButton")
            : (Style)FindResource("QuietButton");
        LandscapeOrientationButton.Style = _orientation == "landscape"
            ? (Style)FindResource("AccentButton")
            : (Style)FindResource("QuietButton");
    }

    /// <summary>
    /// Keeps the virtual camera output size equal to the real capture size.
    ///
    /// Windows Frame Server can retain one media-source instance across client
    /// handles. Merely writing the new size and reopening HALCON can therefore
    /// keep the first advertised resolution forever. Recreate the session after
    /// writing the size so the next handle must negotiate the real frame size.
    /// An already-open grabber is interrupted by this and still has to reopen.
    /// </summary>
    private async Task ApplyCameraOutputSizeAsync(int width, int height)
    {
        if (!App.IsPrimaryInstance || width <= 0 || height <= 0) return;
        var changed = _cameraOutputWidth != width || _cameraOutputHeight != height;
        _cameraOutputWidth = width;
        _cameraOutputHeight = height;
        _cameraOutputConfig.Write(width, height);
        UpdateVirtualCameraOutputText();
        if (!changed) return;

        ShowVirtualCameraNotice(width, height);
        try
        {
            var restarted = await Task.Run(_virtualCamera.RestartIfRunning);
            if (restarted) VirtualCameraStatus.Text = "已安装 · 已按真实尺寸重启";
        }
        catch (Exception error)
        {
            VirtualCameraStatus.Text = "已安装 · 尺寸更新失败";
            OperationStatus.Text = $"虚拟相机尺寸更新失败：{error.Message}";
        }
    }

    /// <summary>
    /// Shows the size a freshly opened virtual camera handle negotiates. This
    /// is the size the receiver publishes, not the size of an already open
    /// HALCON grabber.
    /// </summary>
    private void UpdateVirtualCameraOutputText()
    {
        VirtualCameraOutputText.Text = _cameraOutputWidth > 0 && _cameraOutputHeight > 0
            ? $"HALCON 输出 {_cameraOutputWidth}×{_cameraOutputHeight}"
            : "HALCON 输出 —";
    }

    /// <summary>
    /// Tells the user that the published size changed. Media Foundation fixes
    /// the media type when the device is opened, so a running grabber keeps
    /// the old size until it is reopened.
    /// </summary>
    private void ShowVirtualCameraNotice(int width, int height)
    {
        VirtualCameraNoticeText.Text =
            $"虚拟相机已切换为真实尺寸 {width}×{height}，请重新打开 HALCON 采集句柄。";
        VirtualCameraNoticeText.Visibility = Visibility.Visible;
    }

    private void ClearVirtualCameraNotice()
    {
        VirtualCameraNoticeText.Text = "";
        VirtualCameraNoticeText.Visibility = Visibility.Collapsed;
    }

    private async Task SendAndReportAsync(string type, object? payload = null)
    {
        await RunOperationAsync(async () =>
        {
            var response = await _control.SendAsync(type, payload);
            EnsureSuccess(response);
            OperationStatus.Text = $"命令成功 · {FormatPayload(response.Payload)}";
        });
    }

    private void AdjustZoom_Click(object sender, RoutedEventArgs e)
    {
        var delta = (sender as Button)?.Tag as string == "out" ? -0.25 : 0.25;
        ZoomSlider.Value = Math.Clamp(ZoomSlider.Value + delta, ZoomSlider.Minimum, ZoomSlider.Maximum);
    }

    private async Task StartVideoAsync()
    {
        _receiver.PreferGpuDecoding = PreferGpuDecodingCheckBox.IsChecked == true;
        _receiver.GpuDecoderExecutable = _captureSave.Load().GpuDecoderExecutable;
        var offer = await _receiver.CreateOfferAsync();
        var response = await _control.SendAsync(
            CommandTypes.StartStream,
            new { type = "offer", sdp = offer });
        EnsureSuccess(response);
        var answer = response.Payload.GetProperty("sdp").GetString()
                     ?? throw new InvalidDataException("手机未返回 WebRTC answer。 ");
        await _receiver.ApplyAnswerAsync(answer);
        OperationStatus.Text = "视频连接已建立，等待首帧。";
        await _receiver.WaitForFirstFrameAsync(TimeSpan.FromSeconds(10));
    }

    private async Task ResumeVideoAfterChangeAsync(JsonElement capabilities, long previousFrames)
    {
        var retained = capabilities.TryGetProperty("streaming", out var streaming) && streaming.ValueKind == JsonValueKind.True && _receiver.IsConnected;
        if (!retained) { await StartVideoAsync(); return; }
        var width = capabilities.TryGetProperty("captureWidth", out var w) && w.TryGetInt32(out var valueW) ? valueW : 0;
        var height = capabilities.TryGetProperty("captureHeight", out var h) && h.TryGetInt32(out var valueH) ? valueH : 0;
        await _receiver.WaitForChangedFrameAsync(previousFrames, width, height);
    }

    private async Task RunCameraChangeAsync(Func<Task> operation)
    {
        if (_cameraChangeInProgress) return;
        _cameraChangeInProgress = true;
        ResolutionPanel.IsEnabled = false;
        PortraitOrientationButton.IsEnabled = false;
        LandscapeOrientationButton.IsEnabled = false;
        try { await RunOperationAsync(operation); }
        finally
        {
            ResolutionPanel.IsEnabled = true;
            PortraitOrientationButton.IsEnabled = true;
            LandscapeOrientationButton.IsEnabled = true;
            _cameraChangeInProgress = false;
        }
    }

    private void Receiver_FrameReady(object? sender, VideoFrame frame)
    {
        var publishStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _sharedFrames?.Publish(frame);
        Volatile.Write(ref _publishMilliseconds, System.Diagnostics.Stopwatch.GetElapsedTime(publishStart).TotalMilliseconds);
        Volatile.Write(ref _frameProcessingError, null);
        // The renderer consumes the pending frame, so a second copy is kept
        // for saving. A save request can arrive between two frames, and it
        // has to find a frame to write.
        Interlocked.Exchange(ref _lastFrame, frame);
        Interlocked.Exchange(ref _latestFrame, frame);
        if (_lastCaptureWidth != frame.Width || _lastCaptureHeight != frame.Height)
        {
            _lastCaptureWidth = frame.Width;
            _lastCaptureHeight = frame.Height;
            Dispatcher.BeginInvoke(() => ApplyCameraOutputSizeAsync(frame.Width, frame.Height));
        }
        if (!_previewVisible || Interlocked.Exchange(ref _renderScheduled, 1) != 0) return;
        Dispatcher.BeginInvoke(RenderLatestFrame, DispatcherPriority.Render);
    }

    private void RenderLatestFrame()
    {
        try
        {
            var frame = Interlocked.Exchange(ref _latestFrame, null);
            if (frame is null) return;
            if (_previewBitmap is null ||
                _previewBitmap.PixelWidth != frame.Width ||
                _previewBitmap.PixelHeight != frame.Height)
            {
                _previewBitmap = new WriteableBitmap(
                    frame.Width,
                    frame.Height,
                    96,
                    96,
                    PixelFormats.Bgr24,
                    null);
                PreviewImage.Source = _previewBitmap;
            }
            _previewBitmap.WritePixels(
                new Int32Rect(0, 0, frame.Width, frame.Height),
                frame.Bgr24,
                frame.Stride,
                0);
            EmptyPreview.Visibility = Visibility.Collapsed;
            Interlocked.Increment(ref _renderedFrames);
            var previewSize = PreviewImage.ActualWidth > 0 && PreviewImage.ActualHeight > 0
                ? $"{frame.Width}×{frame.Height}"
                : $"{frame.Width}×{frame.Height}";
            CaptureResolutionText.Text = $"采集 {frame.Width}×{frame.Height}";
            PreviewResolutionText.Text = $"预览 {previewSize}";
            OperationStatus.Text = $"实时画面 · {frame.Width}×{frame.Height} · 固定镜头 1.0×";
        }
        finally
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
            if (_latestFrame is not null && Interlocked.Exchange(ref _renderScheduled, 1) == 0)
                Dispatcher.BeginInvoke(RenderLatestFrame, DispatcherPriority.Render);
        }
    }

    private async Task CaptureAsync()
    {
        await RunOperationAsync(async () =>
        {
            OperationStatus.Text = "正在拍照…";
            var response = await _control.SendAsync(CommandTypes.Capture, new { returnImage = true });
            EnsureSuccess(response);
            var fileName = response.Payload.GetProperty("fileName").GetString() ?? $"ANT_{DateTime.Now:yyyyMMdd_HHmmss}.jpg";
            var base64 = response.Payload.TryGetProperty("imageBase64", out var imageValue)
                ? imageValue.GetString()
                : response.Payload.TryGetProperty("jpegBase64", out var legacyValue)
                    ? legacyValue.GetString()
                    : null;
            if (base64 is null) throw new InvalidDataException("手机未返回照片内容。 ");
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "Ant Mobile Camera");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, Path.GetFileName(fileName));
            await File.WriteAllBytesAsync(path, Convert.FromBase64String(base64));
            ShowSaveFeedback(path);
        });
    }

    private async Task RunOperationAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            OperationStatus.Text = $"操作失败：{error.Message}";
        }
    }

    private static void EnsureSuccess(CommandResponse response)
    {
        if (!response.Success)
            throw new InvalidOperationException($"{response.ErrorCode}: {response.ErrorMessage}");
    }

    private static string FormatPayload(JsonElement payload) =>
        payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "完成" : payload.GetRawText();

    protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_cleanupComplete) { base.OnClosing(e); return; }
        e.Cancel = true;
        base.OnClosing(e);
        if (!_exitRequested) { Hide(); return; }
        if (_isExiting) return;
        _isExiting = true;
        try { await CleanupAsync(); }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
        finally
        {
            _tray?.Dispose();
            _tray = null;
            _cleanupComplete = true;
            Close();
        }
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = $"Ant Camera {DateTimeOffset.Now:O}\n程序：{AppContext.BaseDirectory}\n{DiagnosticsStatus.Text}\n解码：{_receiver.DecoderStatus}；预览：WPF；发布：BGR24\n";
            using var registration = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Classes\CLSID\{570b1532-4fcb-472f-ae37-b5daf86abfd4}\InprocServer32");
            text += $"虚拟相机：{registration?.GetValue(null)}\n本次 APP 启动：{_diagnosticSessionStarted:O}\n手机统计：{_phoneStatsJson}\n";
            text += $"接收会话日志：{_receiver.DiagnosticLogPath ?? "未创建"}\n{_receiver.ReadDiagnosticTail()}\n";
            if (_receiver.DiagnosticLogError is { } logError) text += $"日志写入错误：{logError}\n";
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ant Mobile Camera");
            if (Directory.Exists(directory))
            {
                var logs = new DirectoryInfo(directory).GetFiles("capture-*.log")
                    .Where(file => file.LastWriteTimeUtc >= _diagnosticSessionStarted)
                    .OrderByDescending(file => file.LastWriteTimeUtc).Take(2).ToArray();
                if (logs.Length == 0) text += "本次 APP 启动后没有新的虚拟相机日志；未附加历史日志。\n";
                foreach (var log in logs)
                {
                    using var stream = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (stream.Length > 32768) stream.Seek(-32768, SeekOrigin.End);
                    using var reader = new StreamReader(stream);
                    var currentLines = reader.ReadToEnd().Split('\n').Where(line =>
                        line.Length >= 28 && DateTimeOffset.TryParse(line[..28], out var time) && time.UtcDateTime >= _diagnosticSessionStarted).ToArray();
                    var registered = registration?.GetValue(null) as string;
                    if (registered is not null && currentLines.Any(line => line.Contains("stream-created dll=") && !line.TrimEnd().EndsWith(registered, StringComparison.OrdinalIgnoreCase)))
                        text += "注意：以下宿主加载了与当前注册路径不同的旧虚拟相机 DLL。\n";
                    text += $"\n日志：{log.Name}（仅本次 APP 启动后的记录）\n{string.Join('\n', currentLines)}\n";
                }
            }
            Clipboard.SetText(text);
            OperationStatus.Text = "诊断信息已复制。";
        }
        catch (Exception error) { OperationStatus.Text = $"复制诊断失败：{error.Message}"; }
    }

    private void OpenDiagnosticLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AntCamera", "Logs");
            Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) { OperationStatus.Text = $"打开日志目录失败：{error.Message}"; }
    }

    private void UpdateDiagnostics()
    {
        if (++_diagnosticTicks % 3 == 0 && _phoneStatsSupported && _control.IsConnected && !_phoneStatsBusy)
            _ = RefreshPhoneDiagnosticsAsync();
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var seconds = System.Diagnostics.Stopwatch.GetElapsedTime(_previousSampleTime, now).TotalSeconds;
        var decoded = _receiver.DecodedFrames;
        var encoded = _receiver.EncodedFrames;
        var rendered = Interlocked.Read(ref _renderedFrames);
        var frame = Volatile.Read(ref _lastFrame);
        var age = frame is null ? "无帧" : $"距最近发布帧 {(DateTimeOffset.UtcNow - frame.ReceivedAt).TotalSeconds:F1}s";
        var receiveFps = (encoded - _previousEncoded) / Math.Max(seconds, 0.001);
        var decodeFps = (decoded - _previousDecoded) / Math.Max(seconds, 0.001);
        var previewFps = (rendered - _previousRendered) / Math.Max(seconds, 0.001);
        UpdatePrimaryMetrics(receiveFps, decodeFps, previewFps, frame);
        var preview = _previewVisible ? $"预览 {(rendered - _previousRendered) / Math.Max(seconds, 0.001):F1} fps" : "预览已暂停（后台）";
        DecoderStatusText.Text = $"解码器：{_receiver.DecoderStatus} · 预览：WPF · 共享帧：BGR24";
        DiagnosticsStatus.Text = $"收流 {(encoded - _previousEncoded) / Math.Max(seconds, 0.001):F1} fps · 解码 {(decoded - _previousDecoded) / Math.Max(seconds, 0.001):F1} fps ({_receiver.DecodeTimingLabel} {_receiver.DecodeMilliseconds:F1}ms) · {preview} · {age} · 发布 {Volatile.Read(ref _publishMilliseconds):F1}ms";
        DiagnosticsStatus.Text += $"\n{_receiver.FeedbackStatus} · 反馈报告 {_receiver.FeedbackReports}";
        DiagnosticsStatus.Text += $" · 解码排队 {_receiver.DecodeQueueMilliseconds:F1}ms · 溢出/恢复丢帧 {_receiver.DecodeQueueDrops}";
        var error = Volatile.Read(ref _frameProcessingError);
        if (error is not null) DiagnosticsStatus.Text += $"\n帧处理失败：{error}";
        if (_receiver.DiagnosticLogError is { } logError) DiagnosticsStatus.Text += $"\n日志写入失败：{logError}";
        _receiver.LogPreview(DiagnosticsStatus.Text);
        _previousDecoded = decoded;
        _previousEncoded = encoded;
        _previousRendered = rendered;
        _previousSampleTime = now;
    }

    private Brush Signal(string role) => (Brush)FindResource(role);

    private string FpsSignal(double fps) => fps >= 24 ? "SignalGood" : fps >= 15 ? "SignalWarning" : "SignalDanger";

    private void UpdatePrimaryMetrics(double received, double decoded, double preview, VideoFrame? frame)
    {
        var connected = _control.IsConnected;
        var hasFrame = connected && frame is not null;
        void Rate(TextBlock element, string label, double fps, bool enabled)
        {
            element.Text = enabled ? fps.ToString("F1") : "—";
            element.Foreground = Signal(enabled ? FpsSignal(fps) : "Muted");
            var state = !enabled ? "暂无数据" : fps >= 24 ? "正常" : fps >= 15 ? "帧率偏低" : "帧率明显偏低";
            System.Windows.Automation.AutomationProperties.SetName(element, $"{label}：{element.Text} 帧每秒，{state}");
        }
        Rate(ReceiveFpsValue, "收流", received, hasFrame);
        Rate(DecodeFpsValue, "解码", decoded, hasFrame);
        Rate(PreviewFpsValue, "预览", preview, hasFrame && _previewVisible);
        PreviewFpsUnit.Text = _previewVisible ? "fps" : "已暂停";
        var ageMs = hasFrame ? Math.Max(0, (DateTimeOffset.UtcNow - frame!.ReceivedAt).TotalMilliseconds) : 0;
        FrameAgeValue.Text = !hasFrame ? "—" : ageMs >= 1000 ? (ageMs / 1000).ToString("F1") : ageMs.ToString("F0");
        FrameAgeUnit.Text = ageMs >= 1000 ? "s" : "ms";
        FrameAgeValue.Foreground = Signal(!hasFrame ? "Muted" : ageMs <= 250 ? "SignalGood" : ageMs <= 1000 ? "SignalWarning" : "SignalDanger");
        System.Windows.Automation.AutomationProperties.SetName(FrameAgeValue, hasFrame ? $"距最近发布帧 {ageMs:F0} 毫秒" : "最近一帧：暂无数据");
        var error = Volatile.Read(ref _frameProcessingError) ?? _receiver.DiagnosticLogError;
        var stateText = !connected ? "未连接" : !hasFrame ? "等待首帧" : error is not null ? "检测到异常 · 展开诊断" :
            ageMs > 1000 ? "画面已停更" : received < 15 ? "收流帧率偏低" :
            decoded < received * 0.8 ? "解码帧率偏低" : received < 24 ? "帧率未达目标" : "视频流畅";
        StreamHealthText.Text = stateText;
        StreamHealthText.Foreground = Signal(!hasFrame ? "Muted" : error is not null || ageMs > 1000 ? "SignalDanger" : received < 24 || decoded < received * 0.8 ? "SignalWarning" : "SignalGood");
        StreamHealthText.ToolTip = error ?? "当前目标 30 fps；颜色配合文字状态表示链路情况。";
    }

    private void UpdatePhoneSummary(JsonElement reports)
    {
        double? capture = null, sent = null, bandwidth = null;
        foreach (var report in reports.EnumerateArray())
        {
            if (!report.TryGetProperty("values", out var values)) continue;
            var type = report.GetProperty("type").GetString();
            if (type == "media-source" && values.TryGetProperty("framesPerSecond", out var captureValue) && captureValue.TryGetDouble(out var captureNumber)) capture = captureNumber;
            if (type == "outbound-rtp" && values.TryGetProperty("framesPerSecond", out var sentValue) && sentValue.TryGetDouble(out var sentNumber)) sent = sentNumber;
            if (type == "candidate-pair" && values.TryGetProperty("nominated", out var nominated) && nominated.ValueKind == JsonValueKind.True &&
                values.TryGetProperty("availableOutgoingBitrate", out var bandwidthValue) && bandwidthValue.TryGetDouble(out var bandwidthNumber)) bandwidth = bandwidthNumber;
        }
        PhoneSummaryText.Inlines.Clear();
        void Add(string label, double number, string unit, string signal)
        {
            if (PhoneSummaryText.Inlines.Count > 0) PhoneSummaryText.Inlines.Add(new Run("   ·   "));
            PhoneSummaryText.Inlines.Add(new Run(label + " "));
            PhoneSummaryText.Inlines.Add(new Run(number.ToString("F1")) { Foreground = Signal(signal), FontWeight = FontWeights.SemiBold });
            PhoneSummaryText.Inlines.Add(new Run(" " + unit));
        }
        if (capture is double captureFps) Add("手机采集", captureFps, "fps", FpsSignal(captureFps));
        if (sent is double sentFps) Add("发送", sentFps, "fps", FpsSignal(sentFps));
        if (bandwidth is double bps) Add("估算带宽", bps / 1000000, "Mbps", "SignalInfo");
        if (PhoneSummaryText.Inlines.Count == 0) PhoneSummaryText.Text = "手机统计已读取 · 展开查看详情";
    }

    private void UpdateBatteryStatus(int? level, string? state)
    {
        if (level is null)
        {
            PhoneBatteryIcon.Text = "▱";
            PhoneBatteryText.Text = "手机电量 —";
            PhoneBatteryIcon.Foreground = PhoneBatteryText.Foreground = Signal("Muted");
            return;
        }

        var percent = Math.Clamp(level.Value, 0, 100);
        var charging = state is "charging" or "full";
        PhoneBatteryIcon.Text = charging ? "ϟ" : "▰";
        PhoneBatteryText.Text = charging ? $"手机电量 {percent}% · 充电中" : $"手机电量 {percent}%";
        var signal = charging || percent > 20 ? "SignalGood" : percent > 10 ? "SignalWarning" : "SignalDanger";
        PhoneBatteryIcon.Foreground = PhoneBatteryText.Foreground = Signal(signal);
        System.Windows.Automation.AutomationProperties.SetName(
            PhoneBatteryBadge,
            charging ? $"手机电量百分之 {percent}，正在充电" : $"手机电量百分之 {percent}");
    }

    private async Task RefreshPhoneDiagnosticsAsync()
    {
        _phoneStatsBusy = true;
        var generation = _phoneStatsGeneration;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var response = await _control.SendAsync(CommandTypes.StreamStats, cancellationToken: timeout.Token);
            if (generation != _phoneStatsGeneration) return;
            EnsureSuccess(response);
            _phoneStatsJson = response.Payload.GetRawText();
            _receiver.LogPhoneStats(response.Payload);
            var descriptions = new List<string>();
            if (response.Payload.TryGetProperty("battery", out var battery) &&
                battery.ValueKind == JsonValueKind.Object &&
                battery.TryGetProperty("level", out var batteryLevel) &&
                batteryLevel.TryGetInt32(out var level))
            {
                var state = battery.TryGetProperty("state", out var batteryState)
                    ? batteryState.GetString()
                    : null;
                UpdateBatteryStatus(level, state);
                descriptions.Add(state is "charging" or "full"
                    ? $"电量 {Math.Clamp(level, 0, 100)}%（充电中）"
                    : $"电量 {Math.Clamp(level, 0, 100)}%");
            }
            else
            {
                UpdateBatteryStatus(null, null);
            }
            if (response.Payload.TryGetProperty("reports", out var reports))
            {
            UpdatePhoneSummary(reports);
            foreach (var report in reports.EnumerateArray())
            {
                if (!report.TryGetProperty("values", out var values)) continue;
                var type = report.GetProperty("type").GetString();
                if (type == "outbound-rtp")
                {
                    if (values.TryGetProperty("framesPerSecond", out var fps)) descriptions.Add($"发送 {fps} fps");
                    if (values.TryGetProperty("qualityLimitationReason", out var reason)) descriptions.Add($"限制原因 {reason}");
                    if (values.TryGetProperty("encoderImplementation", out var encoder)) descriptions.Add($"编码器 {encoder}");
                    if (values.TryGetProperty("targetBitrate", out var target) && target.TryGetDouble(out var targetBps)) descriptions.Add($"编码目标 {targetBps / 1000:F0} kbps");
                }
                if (type == "media-source" && values.TryGetProperty("framesPerSecond", out var captureFps)) descriptions.Add($"采集 {captureFps} fps");
                if (type == "candidate-pair" && values.TryGetProperty("nominated", out var nominated) && nominated.ValueKind == JsonValueKind.True &&
                    values.TryGetProperty("availableOutgoingBitrate", out var available) && available.TryGetDouble(out var availableBps))
                    descriptions.Add($"带宽估计 {availableBps / 1000:F0} kbps");
            }
            }
            PhoneDiagnosticsStatus.Text = descriptions.Count > 0 ? "手机：" + string.Join(" · ", descriptions) : "手机统计已读取，详细计数见复制诊断信息";
        }
        catch (Exception error)
        {
            if (generation == _phoneStatsGeneration)
            {
                _phoneStatsJson = $"手机统计失败：{error.Message}";
                PhoneDiagnosticsStatus.Text = _phoneStatsJson;
                PhoneSummaryText.Text = "手机统计暂不可用 · 展开查看详情";
            }
        }
        finally { _phoneStatsBusy = false; }
    }

    private async Task CleanupAsync()
    {
        _diagnosticsTimer.Stop();
        _discovery.DeviceSeen -= Discovery_DeviceSeen;
        _discovery.DiscoveryFailed -= Discovery_DiscoveryFailed;
        _discovery.DiscoveryActivity -= Discovery_DiscoveryActivity;
        _receiver.FrameReady -= Receiver_FrameReady;
        _control.EventReceived -= ControlClient_EventReceived;
        await _receiver.DisposeAsync();
        await _control.DisposeAsync();
        await _discovery.DisposeAsync();
        _sharedFrames?.Dispose();
        await Task.Run(_virtualCamera.Dispose);
        _hotkeys.Dispose();
    }
}

