using System;
using System.Windows.Input;
using System.Windows.Media;

namespace FullHouseAudio.ViewModels;

/// <summary>An entry in the app picker.</summary>
public sealed class AppItem : ObservableObject
{
    public const string NoneKey = "__none";
    public const string EverythingKey = "__everything";

    public string Key { get; }
    public bool IsNone => Key == NoneKey;
    public bool IsEverything => Key == EverythingKey;
    public bool IsApp => !IsNone && !IsEverything;

    string _displayName;
    public string DisplayName { get => _displayName; set => Set(ref _displayName, value); }

    int _pid;
    public int Pid { get => _pid; set { if (Set(ref _pid, value)) Raise(nameof(IsRunning)); } }
    public bool IsRunning => !IsApp || Pid > 0;

    bool _isPlaying;
    public bool IsPlaying { get => _isPlaying; set => Set(ref _isPlaying, value); }

    ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    public string Glyph => IsEverything ? "\uE7F8" : "\uE711";

    public AppItem(string key, string displayName) { Key = key; _displayName = displayName; }
}

public sealed class SourceSlotViewModel : ObservableObject
{
    readonly Action _changed;
    public int Index { get; }
    public string Letter => Index == 0 ? "A" : "B";
    public string Title => "Source " + Letter;

    public SourceSlotViewModel(int index, Action changed) { Index = index; _changed = changed; }

    AppItem? _selected;
    public AppItem? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) { Raise(nameof(HasApp)); _changed(); } }
    }
    public bool HasApp => _selected != null && !_selected.IsNone;

    double _level;
    public double Level { get => _level; set => Set(ref _level, value); }

    string? _error;
    public string? Error { get => _error; set { if (Set(ref _error, value)) Raise(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_error);

    string _summary = "";
    public string Summary { get => _summary; set => Set(ref _summary, value); }
}

public sealed class SpeakerViewModel : ObservableObject
{
    readonly Action<SpeakerViewModel, bool> _changed; // (speaker, structural)

    public string Id { get; }
    public SpeakerViewModel(string id, Action<SpeakerViewModel, bool> changed, Action<SpeakerViewModel> connect)
    {
        Id = id;
        _changed = changed;
        ConnectCommand = new RelayCommand(() => connect(this), () => !IsConnecting);
    }

    public ICommand ConnectCommand { get; }

    string _name = "";
    public string Name { get => _name; set => Set(ref _name, value); }

    bool _isBluetooth;
    public bool IsBluetooth { get => _isBluetooth; set { if (Set(ref _isBluetooth, value)) { Raise(nameof(Glyph)); Raise(nameof(StatusText)); } } }
    public string Glyph => IsBluetooth ? "\uE702" : "\uE7F5";

    bool _isConnected;
    public bool IsConnected { get => _isConnected; set { if (Set(ref _isConnected, value)) { Raise(nameof(StatusText)); Raise(nameof(CanConnect)); } } }
    public bool CanConnect => IsBluetooth && !IsConnected;

    bool _isDefault;
    public bool IsDefault { get => _isDefault; set => Set(ref _isDefault, value); }

    bool _isConnecting;
    public bool IsConnecting { get => _isConnecting; set { if (Set(ref _isConnecting, value)) Raise(nameof(StatusText)); } }

    bool _isLive;
    public bool IsLive { get => _isLive; set { if (Set(ref _isLive, value)) Raise(nameof(StatusText)); } }

    string? _error;
    public string? Error { get => _error; set { if (Set(ref _error, value)) Raise(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_error);

    public string StatusText =>
        IsConnecting ? "Connecting…" :
        IsLive ? "Playing" :
        IsConnected ? (IsBluetooth ? "Connected" : "Ready") :
        "Not connected";

    SpeakerAssignment _assignment;
    public SpeakerAssignment Assignment
    {
        get => _assignment;
        set
        {
            if (!Set(ref _assignment, value)) return;
            Raise(nameof(IsOff)); Raise(nameof(IsA)); Raise(nameof(IsB)); Raise(nameof(IsBoth));
            _changed(this, true);
        }
    }
    public bool IsOff { get => _assignment == SpeakerAssignment.Off; set { if (value) Assignment = SpeakerAssignment.Off; } }
    public bool IsA { get => _assignment == SpeakerAssignment.A; set { if (value) Assignment = SpeakerAssignment.A; } }
    public bool IsB { get => _assignment == SpeakerAssignment.B; set { if (value) Assignment = SpeakerAssignment.B; } }
    public bool IsBoth { get => _assignment == SpeakerAssignment.Both; set { if (value) Assignment = SpeakerAssignment.Both; } }

    double _volume = 80;
    public double Volume { get => _volume; set { if (Set(ref _volume, Math.Round(value))) _changed(this, false); } }

    double _delayMs;
    public double DelayMs { get => _delayMs; set { if (Set(ref _delayMs, Math.Round(value / 10) * 10)) _changed(this, false); } }

    /// <summary>Perceptual curve so the slider feels even.</summary>
    public float Gain => (float)Math.Pow(Volume / 100.0, 1.7);

    public int[] Slots => Assignment switch
    {
        SpeakerAssignment.A => new[] { 0 },
        SpeakerAssignment.B => new[] { 1 },
        SpeakerAssignment.Both => new[] { 0, 1 },
        _ => Array.Empty<int>(),
    };
}
