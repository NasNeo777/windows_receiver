using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ant.MobileCamera.Receiver.Services;

namespace Ant.MobileCamera.Receiver;

/// <summary>Lets the user configure the capture folder and the global hotkeys.</summary>
public sealed partial class SettingsDialog : Window
{
    public SettingsDialog(AppSettings settings)
    {
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        _directoryBox.Text = settings.CaptureDirectory;
        _saveHotkeyBox.Text = settings.SaveHotkey;
        _orientationHotkeyBox.Text = settings.ToggleOrientationHotkey;
        _allowMultiple.IsChecked = settings.AllowMultipleInstances;
        _preferGpu.IsChecked = settings.PreferGpuDecoding;
        _gpuPathBox.Text = settings.GpuDecoderExecutable ?? "";
        _discoveryTargetsBox.Text = settings.DiscoveryTargets;
        BuildSubnetChoices(settings.SelectedDiscoverySubnets);
    }

    public AppSettings Result { get; private set; } = CaptureSaveService.Default();

    private void BuildSubnetChoices(string selectedValue)
    {
        var allSelected = string.IsNullOrWhiteSpace(selectedValue) || selectedValue == "*";
        var selected = selectedValue.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = DeviceDiscoveryService.GetLocalPrivateSubnetOptions();
        if (options.Count == 0)
        {
            _subnetPanel.Children.Add(new TextBlock { Text = "当前没有检测到可扫描的私有 IPv4 网段", Foreground = System.Windows.Media.Brushes.Gray });
            return;
        }
        foreach (var option in options)
        {
            _subnetPanel.Children.Add(new CheckBox
            {
                Content = $"{option.Cidr}  ·  {option.AdapterName}  ·  本机 {option.LocalAddress}",
                Tag = option.Cidr,
                IsChecked = allSelected || selected.Contains(option.Cidr),
                Margin = new Thickness(0, 3, 0, 3),
            });
        }
    }

    private void SelectAllSubnets_Click(object sender, RoutedEventArgs e) => SetAllSubnets(true);
    private void ClearAllSubnets_Click(object sender, RoutedEventArgs e) => SetAllSubnets(false);

    private void SetAllSubnets(bool selected)
    {
        foreach (var checkBox in _subnetPanel.Children.OfType<CheckBox>()) checkBox.IsChecked = selected;
    }

    private void BrowseGpuDecoder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 FFmpeg GPU 解码组件",
            Filter = "FFmpeg (ffmpeg.exe)|ffmpeg.exe|可执行文件 (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true) _gpuPathBox.Text = dialog.FileName;
    }

    private void ShowValidation(string message)
    {
        ValidationMessage.Text = message;
        ValidationMessage.Visibility = Visibility.Visible;
    }

    private void BrowseDirectory(object? sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择画面保存目录",
            InitialDirectory = Directory.Exists(_directoryBox.Text) ? _directoryBox.Text : null,
        };
        if (dialog.ShowDialog(this) == true) _directoryBox.Text = dialog.FolderName;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var directory = string.IsNullOrWhiteSpace(_directoryBox.Text)
            ? CaptureSaveService.Default().CaptureDirectory
            : _directoryBox.Text.Trim();
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception error)
        {
            ShowValidation($"无法使用该目录：{error.Message}");
            return;
        }

        if (!HotkeyService.TryParse(_saveHotkeyBox.Text, out _, out _) ||
            !HotkeyService.TryParse(_orientationHotkeyBox.Text, out _, out _))
        {
            ShowValidation("快捷键格式无效，请使用如 Ctrl+S 的写法。");
            return;
        }

        var gpuPath = _gpuPathBox.Text.Trim().Trim('"');
        if (gpuPath.Length > 0 && !File.Exists(gpuPath))
        {
            ShowValidation("FFmpeg 路径不存在，请重新选择或留空自动查找。");
            return;
        }
        if (!DeviceDiscoveryService.TryParseAdditionalTargets(_discoveryTargetsBox.Text, out _, out var discoveryError))
        {
            ShowValidation(discoveryError ?? "额外扫描地址格式无效。");
            return;
        }
        var selectedSubnets = string.Join(';', _subnetPanel.Children.OfType<CheckBox>()
            .Where(checkBox => checkBox.IsChecked == true)
            .Select(checkBox => checkBox.Tag as string)
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (selectedSubnets.Length == 0) selectedSubnets = "(none)";
        Result = new AppSettings(directory, _saveHotkeyBox.Text.Trim(), _orientationHotkeyBox.Text.Trim(),
            _allowMultiple.IsChecked == true, _preferGpu.IsChecked == true, gpuPath.Length == 0 ? null : gpuPath,
            _discoveryTargetsBox.Text.Trim(), selectedSubnets);
        DialogResult = true;
    }
}
