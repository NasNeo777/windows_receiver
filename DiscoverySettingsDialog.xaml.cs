using System.Windows;
using System.Windows.Controls;
using Ant.MobileCamera.Receiver.Services;

namespace Ant.MobileCamera.Receiver;

public partial class DiscoverySettingsDialog : Window
{
    private string _selectedValue;

    public DiscoverySettingsDialog(AppSettings settings)
    {
        InitializeComponent();
        _selectedValue = settings.SelectedDiscoverySubnets;
        AdditionalTargetsBox.Text = settings.DiscoveryTargets;
        BuildSubnetChoices();
    }

    public string SelectedDiscoverySubnets { get; private set; } = "*";
    public string DiscoveryTargets { get; private set; } = "";

    private void BuildSubnetChoices()
    {
        SubnetPanel.Children.Clear();
        var allSelected = string.IsNullOrWhiteSpace(_selectedValue) || _selectedValue == "*";
        var selected = _selectedValue.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = DeviceDiscoveryService.GetLocalPrivateSubnetOptions();
        if (options.Count == 0)
        {
            SubnetPanel.Children.Add(new TextBlock { Text = "当前没有检测到私有 IPv4 网段", Foreground = System.Windows.Media.Brushes.Gray });
            return;
        }
        foreach (var option in options)
        {
            SubnetPanel.Children.Add(new CheckBox
            {
                Content = $"{option.Cidr}  ·  {option.AdapterName}",
                ToolTip = $"本机地址 {option.LocalAddress}",
                Tag = option.Cidr,
                IsChecked = allSelected || selected.Contains(option.Cidr),
            });
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetAll(true);
    private void ClearAll_Click(object sender, RoutedEventArgs e) => SetAll(false);
    private void SetAll(bool value)
    {
        foreach (var checkBox in SubnetPanel.Children.OfType<CheckBox>()) checkBox.IsChecked = value;
    }

    private void RefreshAdapters_Click(object sender, RoutedEventArgs e)
    {
        _selectedValue = string.Join(';', SelectedCidrs());
        if (_selectedValue.Length == 0) _selectedValue = "(none)";
        BuildSubnetChoices();
    }

    private IEnumerable<string> SelectedCidrs() => SubnetPanel.Children.OfType<CheckBox>()
        .Where(checkBox => checkBox.IsChecked == true)
        .Select(checkBox => checkBox.Tag as string)
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value!);

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var targets = AdditionalTargetsBox.Text.Trim();
        if (!DeviceDiscoveryService.TryParseAdditionalTargets(targets, out _, out var error))
        {
            ValidationMessage.Text = error;
            ValidationMessage.Visibility = Visibility.Visible;
            return;
        }
        DiscoveryTargets = targets;
        SelectedDiscoverySubnets = string.Join(';', SelectedCidrs());
        if (SelectedDiscoverySubnets.Length == 0) SelectedDiscoverySubnets = "(none)";
        DialogResult = true;
    }
}
