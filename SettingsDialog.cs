using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ant.MobileCamera.Receiver.Services;

namespace Ant.MobileCamera.Receiver;

/// <summary>Lets the user configure the capture folder and the global hotkeys.</summary>
public sealed class SettingsDialog : Window
{
    private readonly TextBox _directoryBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox _saveHotkeyBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox _orientationHotkeyBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly CheckBox _allowMultiple = new() { Content = "允许多开", Margin = new Thickness(0, 16, 0, 0), MinHeight = 28 };

    public SettingsDialog(AppSettings settings)
    {
        Title = "Ant Camera 设置";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#111418"));
        Foreground = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F4F5F3"));
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");

        _directoryBox.Text = settings.CaptureDirectory;
        _saveHotkeyBox.Text = settings.SaveHotkey;
        _orientationHotkeyBox.Text = settings.ToggleOrientationHotkey;
        _allowMultiple.IsChecked = settings.AllowMultipleInstances;

        var root = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        root.Children.Add(Header("保存目录"));
        root.Children.Add(_directoryBox);

        var browse = new Button
        {
            Content = "浏览…",
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 7, 14, 7),
        };
        browse.Click += BrowseDirectory;
        root.Children.Add(browse);

        root.Children.Add(Header("保存画面快捷键"));
        root.Children.Add(_saveHotkeyBox);
        root.Children.Add(Header("切换横竖屏快捷键"));
        root.Children.Add(_orientationHotkeyBox);

        var hint = new TextBlock
        {
            Text = "格式如 Ctrl+S、Ctrl+Shift+A。快捷键为全局生效，无需先点选本窗口。",
            Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#9DA6AE")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0),
        };
        root.Children.Add(hint);
        root.Children.Add(_allowMultiple);
        root.Children.Add(new TextBlock
        {
            Text = "关闭时，重复启动会显示已有窗口。开启后可打开多个预览窗口；HALCON 和全局快捷键由首个实例提供。下次启动生效。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(173, 183, 195)),
            FontSize = 12,
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        var cancel = new Button { Content = "取消", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => { DialogResult = false; };
        var confirm = new Button { Content = "保存", Padding = new Thickness(16, 8, 16, 8) };
        confirm.Click += Confirm_Click;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        root.Children.Add(buttons);

        Content = root;
    }

    public AppSettings Result { get; private set; } = CaptureSaveService.Default();

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Margin = new Thickness(0, 16, 0, 0),
    };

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
            MessageBox.Show(this, $"无法使用该目录：{error.Message}", "Ant Camera", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!HotkeyService.TryParse(_saveHotkeyBox.Text, out _, out _) ||
            !HotkeyService.TryParse(_orientationHotkeyBox.Text, out _, out _))
        {
            MessageBox.Show(this, "快捷键格式无效，请使用如 Ctrl+S 的写法。", "Ant Camera", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Result = new AppSettings(directory, _saveHotkeyBox.Text.Trim(), _orientationHotkeyBox.Text.Trim(), _allowMultiple.IsChecked == true);
        DialogResult = true;
    }
}
