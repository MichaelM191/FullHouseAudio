using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FullHouseAudio.Services;
using NAudio.CoreAudioApi;
using QRCoder;

namespace FullHouseAudio.ViewModels;

/// <summary>The phone remote: pairing, the state the phone sees, and the commands it can send.</summary>
public sealed partial class MainViewModel : RemoteServer.IHandler
{
    RemoteServer? _remote;
    MMDevice? _pcDevice; // Windows' default output, for the phone's "PC volume" control
    readonly Dictionary<string, byte[]?> _iconPngCache = new();

    // FHA_REMOTE_CODE fixes the code for automated testing; normally it's a saved random 6-digit code.
    public string PairCode => Environment.GetEnvironmentVariable("FHA_REMOTE_CODE") is { Length: > 0 } test ? test : _settings.PairCode ??= NewPairCode();

    static string NewPairCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("000000");

    bool _showRemotePanel;
    public bool ShowRemotePanel { get => _showRemotePanel; set => Set(ref _showRemotePanel, value); }

    ImageSource? _remoteQr;
    public ImageSource? RemoteQr { get => _remoteQr; private set => Set(ref _remoteQr, value); }

    string _remoteAddress = "";
    public string RemoteAddress { get => _remoteAddress; private set => Set(ref _remoteAddress, value); }

    string? _remoteError;
    public string? RemoteError { get => _remoteError; private set { if (Set(ref _remoteError, value)) Raise(nameof(HasRemoteError)); } }
    public bool HasRemoteError => !string.IsNullOrEmpty(_remoteError);

    bool _phoneConnected;
    public bool PhoneConnected { get => _phoneConnected; private set => Set(ref _phoneConnected, value); }

    ICommand? _openRemote, _closeRemote, _newCode;
    public ICommand OpenRemoteCommand => _openRemote ??= new RelayCommand(() => { BuildRemoteQr(); ShowRemotePanel = true; });
    public ICommand CloseRemoteCommand => _closeRemote ??= new RelayCommand(() => ShowRemotePanel = false);
    public ICommand NewPairCodeCommand => _newCode ??= new RelayCommand(() =>
    {
        _settings.PairCode = NewPairCode();
        Raise(nameof(PairCode));
        BuildRemoteQr();
        SaveNow();
    });

    void StartRemote()
    {
        _remote = new RemoteServer(this);
        _remote.Start();
        RemoteError = _remote.StartError;
        if (string.IsNullOrEmpty(_settings.PairCode)) { _ = PairCode; SaveNow(); }
        BuildRemoteQr();
    }

    void BuildRemoteQr()
    {
        if (_remote == null || _remote.Port == 0) return;
        var hosts = RemoteServer.GetLanAddresses();
        RemoteAddress = hosts.Count > 0
            ? string.Join("   or   ", hosts.Select(h => $"{h}:{_remote.Port}"))
            : "This PC isn't on a network right now";
        // The phone app scans this to learn where the PC is and the pairing code.
        string payload = JsonSerializer.Serialize(new { fha = 1, hosts, port = _remote.Port, code = PairCode, name = Environment.MachineName });
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(12, new byte[] { 14, 16, 20 }, new byte[] { 255, 255, 255 }, true);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(png);
            img.EndInit();
            img.Freeze();
            RemoteQr = img;
        }
        catch { RemoteQr = null; }
    }

    void TickRemote() => PhoneConnected = _remote?.HasRecentClient ?? false;

    // ---------- PC (Windows) volume ----------

    void RefreshPcDevice()
    {
        try
        {
            _pcDevice?.Dispose();
            using var en = new MMDeviceEnumerator();
            _pcDevice = en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : null;
        }
        catch { _pcDevice = null; }
    }

    double PcVolume
    {
        get { try { return Math.Round((_pcDevice?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0) * 100); } catch { return 0; } }
        set { try { if (_pcDevice != null) _pcDevice.AudioEndpointVolume.MasterVolumeLevelScalar = (float)Math.Clamp(value / 100, 0, 1); } catch { } }
    }

    bool PcMuted
    {
        get { try { return _pcDevice?.AudioEndpointVolume.Mute ?? false; } catch { return false; } }
        set { try { if (_pcDevice != null) _pcDevice.AudioEndpointVolume.Mute = value; } catch { } }
    }

    // ---------- RemoteServer.IHandler (called from the network thread) ----------

    public Task<object> GetStateAsync() => _ui.InvokeAsync(BuildRemoteState).Task;

    public async Task<string?> RunCommandAsync(JsonElement command)
    {
        // Copy the command so it outlives the request's JsonDocument while we hop to the UI thread.
        var copy = command.Clone();
        return await await _ui.InvokeAsync(() => RunCommandOnUiAsync(copy));
    }

    public Task<byte[]?> GetIconPngAsync(string appKey) => _ui.InvokeAsync(() =>
    {
        if (_iconPngCache.TryGetValue(appKey, out var cached)) return cached;
        byte[]? png = null;
        if (Apps.FirstOrDefault(a => a.Key == appKey)?.Icon is BitmapSource icon)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(icon));
            using var ms = new MemoryStream();
            enc.Save(ms);
            png = ms.ToArray();
            _iconPngCache[appKey] = png;
        }
        return png;
    }).Task;

    object BuildRemoteState() => new
    {
        pc = Environment.MachineName,
        running = IsRunning,
        status = Status,
        statusWarning = StatusIsWarning,
        master = MasterVolume,
        masterMuted = MasterMuted,
        pcVolume = PcVolume,
        pcMuted = PcMuted,
        pcDevice = _pcDevice != null ? DeviceService.SafeName(_pcDevice) : "",
        muteLaptop = MuteLaptop,
        sources = Slots.Select(s => new
        {
            slot = s.Index,
            letter = s.Letter,
            key = s.Selected?.Key ?? AppItem.NoneKey,
            name = s.Selected?.DisplayName ?? "Nothing",
            level = Math.Round(s.Level, 3),
            summary = s.Summary,
            error = s.Error,
        }),
        apps = Apps.Select(a => new
        {
            key = a.Key,
            name = a.DisplayName,
            kind = a.IsNone ? "none" : a.IsEverything ? "everything" : "app",
            playing = a.IsPlaying,
            running = a.IsRunning,
            hasIcon = a.Icon != null,
        }),
        speakers = AllSpeakers
            .Where(s => ShowAllOutputs || s.IsBluetooth || s.Assignment != SpeakerAssignment.Off)
            .Select(s => new
            {
                id = s.Id,
                name = s.Name,
                bluetooth = s.IsBluetooth,
                connected = s.IsConnected,
                connecting = s.IsConnecting,
                live = s.IsLive,
                assignment = s.Assignment.ToString(),
                volume = s.Volume,
                delay = s.DelayMs,
                status = s.StatusText,
                error = s.Error,
            }),
    };

    async Task<string?> RunCommandOnUiAsync(JsonElement c)
    {
        string action = c.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
        double Num() => c.GetProperty("value").GetDouble();
        bool Flag() => c.GetProperty("value").GetBoolean();
        SpeakerViewModel? Speaker() => c.TryGetProperty("id", out var id) ? AllSpeakers.FirstOrDefault(s => s.Id == id.GetString()) : null;

        try
        {
            switch (action)
            {
                case "start": if (!IsRunning) await ToggleRunAsync(); return null;
                case "stop": if (IsRunning) await ToggleRunAsync(); return null;
                case "master": MasterVolume = Num(); return null;
                case "masterMute": MasterMuted = Flag(); return null;
                case "pcVolume": PcVolume = Num(); return null;
                case "pcMute": PcMuted = Flag(); return null;
                case "muteLaptop": MuteLaptop = Flag(); return null;

                case "source":
                {
                    int slot = c.GetProperty("slot").GetInt32();
                    string key = c.GetProperty("key").GetString() ?? AppItem.NoneKey;
                    var app = Apps.FirstOrDefault(x => x.Key == key);
                    if (slot is < 0 or > 1 || app == null) return "That app isn't available any more.";
                    Slots[slot].Selected = app;
                    return null;
                }

                case "speakerAssign":
                {
                    var s = Speaker();
                    if (s == null) return "Speaker not found.";
                    if (!Enum.TryParse<SpeakerAssignment>(c.GetProperty("value").GetString(), out var asg)) return "Unknown choice.";
                    s.Assignment = asg;
                    return null;
                }
                case "speakerVolume":
                {
                    var s = Speaker();
                    if (s == null) return "Speaker not found.";
                    s.Volume = Math.Clamp(Num(), 0, 100);
                    return null;
                }
                case "speakerDelay":
                {
                    var s = Speaker();
                    if (s == null) return "Speaker not found.";
                    s.DelayMs = Math.Clamp(Num(), 0, 600);
                    return null;
                }
                case "connect":
                {
                    var s = Speaker();
                    if (s == null) return "Speaker not found.";
                    if (s.ConnectCommand.CanExecute(null)) s.ConnectCommand.Execute(null);
                    return null;
                }
            }
            return "Unknown command.";
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return "Bad command.";
        }
    }
}
