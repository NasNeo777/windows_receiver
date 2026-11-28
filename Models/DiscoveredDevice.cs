using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Ant.MobileCamera.Receiver.Models;

public sealed class DiscoveredDevice : INotifyPropertyChanged
{
    private string _address = string.Empty;
    private string _name = string.Empty;
    private string _platform = string.Empty;
    private int _controlPort;
    private DateTimeOffset _lastSeen;
    private bool _isOnline;

    public required string Id { get; init; }
    public string Address { get => _address; set => SetField(ref _address, value); }
    public string Name { get => _name; set => SetField(ref _name, value); }
    public string Platform { get => _platform; set => SetField(ref _platform, value); }
    public int ControlPort { get => _controlPort; set => SetField(ref _controlPort, value); }
    public DateTimeOffset LastSeen { get => _lastSeen; set => SetField(ref _lastSeen, value); }
    public bool IsOnline { get => _isOnline; set => SetField(ref _isOnline, value); }
    public IReadOnlyList<string> Capabilities { get; set; } = [];

    public string Summary => $"{Name} · {Platform} · {Address}:{ControlPort}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName is nameof(Address) or nameof(Name) or nameof(Platform) or nameof(ControlPort))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
    }
}

