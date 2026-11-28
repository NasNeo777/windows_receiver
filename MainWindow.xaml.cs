using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ant.MobileCamera.Receiver.Models;
using Ant.MobileCamera.Receiver.Protocol;
using Ant.MobileCamera.Receiver.Services;

namespace Ant.MobileCamera.Receiver;

public partial class MainWindow : Window
{
    private readonly DeviceDiscoveryService _discovery = new();
    private readonly ControlClient _control = new();
    private readonly WebRtcReceiverService _receiver = new();
    private readonly SharedFrameWriter _sharedFrames = new();
    private readonly VirtualCameraService _virtualCamera = new();
    private readonly VirtualCameraInstallerService _virtualCameraInstaller = new();
    private readonly CaptureSaveService _captureSave = new();
    private readonly CameraOutputConfigWriter _cameraOutputConfig = new();
    private readonly HotkeyService _hotkeys = new();
    private readonly Dictionary<string, DiscoveredDevice> _byId = [];
    private VideoFrame? _latestFrame;
    private WriteableBitmap? _previewBitmap;
    private int _renderScheduled;
    private string _orientation = "portrait";
    private bool _hotkeysRegistered;

    public ObservableCollection<DiscoveredDevice> Devices { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        _discovery.DeviceSeen += Discovery_DeviceSeen;
        _receiver.FrameReady += Receiver_FrameReady;
        _receiver.ConnectionStateChanged += (_, state) =>
            Dispatcher.BeginInvoke(() => OperationStatus.Text = $"视频连接：{state}");
        _discovery.Start();
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateVirtualCameraInstallState();
        ApplySettingsToUi();
        RegisterHotkeys();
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
            _virtualCamera.Dispose();
            await _virtualCameraInstaller.UninstallAsync();
            VirtualCameraStatus.Text = "未安装";
            OperationStatus.Text = "虚拟相机已卸载。";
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
        }
        finally
        {
            UpdateVirtualCameraInstallState();
        }
    }

    private void UpdateVirtualCameraInstallState()
    {
        var installed = _virtualCameraInstaller.IsInstalled;
        VirtualCameraStatus.Text = installed ? "已安装" : "未安装";
        InstallVirtualCameraButton.IsEnabled = !installed;
        UninstallVirtualCameraButton.IsEnabled = installed;
    }

    private void Discovery_DeviceSeen(object? sender, DiscoveredDevice incoming)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_byId.TryGetValue(incoming.Id, out var existing))
            {
                _byId.Add(incoming.Id, incoming);
                Devices.Add(incoming);
            }
            else
            {
                existing.Name = incoming.Name;
                existing.Platform = incoming.Platform;
                existing.Address = incoming.Address;
                existing.ControlPort = incoming.ControlPort;
                existing.Capabilities = incoming.Capabilities;
                existing.LastSeen = incoming.LastSeen;
                existing.IsOnline = true;
            }
            DiscoveryStatus.Text = $"已发现 {Devices.Count} 台设备";
        });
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
            OperationStatus.Text = $"已连接 {device.Name}，正在建立视频…";
            await StartVideoAsync();
        });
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

    private async void ResolutionButton_Click(object sender, RoutedEventArgs e)
    {
        var preset = (sender as Button)?.Tag as string ?? "recommended";
        await RunOperationAsync(async () =>
        {
            OperationStatus.Text = "正在切换分辨率…";
            var response = await _control.SendAsync(CommandTypes.SetResolution, new { preset });
            EnsureSuccess(response);
            await StartVideoAsync();
        });
    }

    private async void FlashButton_Click(object sender, RoutedEventArgs e)
    {
        var mode = (sender as Button)?.Tag as string ?? "off";
        await SendAndReportAsync(CommandTypes.SetFlash, new { mode });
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
        var offer = await _receiver.CreateOfferAsync();
        var response = await _control.SendAsync(
            CommandTypes.StartStream,
            new { type = "offer", sdp = offer });
        EnsureSuccess(response);
        var answer = response.Payload.GetProperty("sdp").GetString()
                     ?? throw new InvalidDataException("手机未返回 WebRTC answer。 ");
        await _receiver.ApplyAnswerAsync(answer);
        OperationStatus.Text = "视频连接已建立，等待首帧。";
    }

    private void Receiver_FrameReady(object? sender, VideoFrame frame)
    {
        _sharedFrames.Publish(frame);
        Interlocked.Exchange(ref _latestFrame, frame);
        if (Interlocked.Exchange(ref _renderScheduled, 1) != 0) return;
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
            OperationStatus.Text = $"照片已保存：{path}";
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

    protected override async void OnClosed(EventArgs e)
    {
        _discovery.DeviceSeen -= Discovery_DeviceSeen;
        _receiver.FrameReady -= Receiver_FrameReady;
        await _receiver.DisposeAsync();
        await _control.DisposeAsync();
        await _discovery.DisposeAsync();
        _sharedFrames.Dispose();
        _virtualCamera.Dispose();
        base.OnClosed(e);
    }
}

