using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ant.MobileCamera.Receiver.Services;

namespace Ant.MobileCamera.Receiver;

/// <summary>Lets the user configure the capture folder and the global hotkeys.</summary>
public sealed partial class SettingsDialog : Window
{
    private readonly AppSettings _initialSettings;

    public SettingsDialog(AppSettings settings)
    {
        _initialSettings = settings;
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        _directoryBox.Text = settings.CaptureDirectory;
        _saveHotkeyBox.Text = settings.SaveHotkey;
        _orientationHotkeyBox.Text = settings.ToggleOrientationHotkey;
        _allowMultiple.IsChecked = settings.AllowMultipleInstances;
        _preferGpu.IsChecked = settings.PreferGpuDecoding;
        _gpuPathBox.Text = settings.GpuDecoderExecutable ?? "";
    }

    public AppSettings Result { get; private set; } = CaptureSaveService.Default();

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
        Result = _initialSettings with
        {
            CaptureDirectory = directory,
            SaveHotkey = _saveHotkeyBox.Text.Trim(),
            ToggleOrientationHotkey = _orientationHotkeyBox.Text.Trim(),
            AllowMultipleInstances = _allowMultiple.IsChecked == true,
            PreferGpuDecoding = _preferGpu.IsChecked == true,
            GpuDecoderExecutable = gpuPath.Length == 0 ? null : gpuPath,
        };
        DialogResult = true;
    }
}
