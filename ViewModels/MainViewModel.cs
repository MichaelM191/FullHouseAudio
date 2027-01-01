using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using FullHouseAudio.Audio;
using FullHouseAudio.Interop;
using FullHouseAudio.Services;

namespace FullHouseAudio.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    readonly AudioEngine _engine = new();
    readonly DeviceService _devices = new();
    readonly AppSessionService _appService = new();
    readonly AppSettings _settings = AppSettings.Load();
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    readonly DispatcherTimer _meterTimer, _appTimer, _applyDebounce, _deviceDebounce, _saveDebounce;
    bool _loading = true;
    bool _applyAgain;
    bool _applying;

    public ObservableCollection<AppItem> Apps { get; } = new();
    public ObservableCollection<SpeakerViewModel> AllSpeakers { get; } = new();
    public ICollectionView Speakers { get; }
    public SourceSlotViewModel SourceA { get; }
    public SourceSlotViewModel SourceB { get; }
    SourceSlotViewModel[] Slots => new[] { SourceA, SourceB };

    public ICommand ToggleRunCommand { get; }
    public ICommand AddBluetoothCommand { get; }

    bool _isRunning;
    public bool IsRunning { get => _isRunning; private set { if (Set(ref _isRunning, value)) UpdateStatus(); } }

    bool _showAllOutputs;
    public bool ShowAllOutputs
    {
        get => _showAllOutputs;
        set { if (Set(ref _showAllOutputs, value)) { Speakers.Refresh(); RaiseCounts(); QueueSave(); } }
    }

    bool _muteLaptop;
    public bool MuteLaptop
    {
        get => _muteLaptop;
        set { if (Set(ref _muteLaptop, value)) { QueueSave(); if (IsRunning) QueueApply(); } }
    }

    double _masterVolume = 100;
    /// <summary>Scales every speaker at once; each speaker keeps its own balance relative to the others.</summary>
    public double MasterVolume
    {
        get => _masterVolume;
        set
        {
            if (!Set(ref _masterVolume, Math.Round(Math.Clamp(value, 0, 100)))) return;
            if (_masterVolume > 0 && MasterMuted) MasterMuted = false; // dragging the slider un-mutes
            Raise(nameof(MasterGlyph));
            PushAllVolumes();
            QueueSave();
        }
    }

    bool _masterMuted;
    public bool MasterMuted
    {
        get => _masterMuted;
        set { if (Set(ref _masterMuted, value)) { Raise(nameof(MasterGlyph)); PushAllVolumes(); } }
    }

    public string MasterGlyph => MasterMuted || MasterVolume == 0 ? "\uE74F" : MasterVolume < 34 ? "\uE993" : MasterVolume < 67 ? "\uE994" : "\uE995";
    public ICommand ToggleMasterMuteCommand { get; }

    float EffectiveGain(SpeakerViewModel s) => MasterMuted ? 0f : s.Gain * (float)Math.Pow(MasterVolume / 100.0, 1.7);

    void PushAllVolumes()
    {
        foreach (var s in AllSpeakers) _engine.SetLive(s.Id, EffectiveGain(s), (int)s.DelayMs);
    }

    string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    bool _statusIsWarning;
    public bool StatusIsWarning { get => _statusIsWarning; private set => Set(ref _statusIsWarning, value); }

    public bool HasNoSpeakers => !Speakers.Cast<object>().Any();
    public int ConnectedBluetoothCount => AllSpeakers.Count(s => s.IsBluetooth && s.IsConnected);

    public MainViewModel()
    {
        SourceA = new SourceSlotViewModel(0, OnSourceChanged);
        SourceB = new SourceSlotViewModel(1, OnSourceChanged);
        Speakers = new ListCollectionView(AllSpeakers) { Filter = o => o is SpeakerViewModel s && (ShowAllOutputs || s.IsBluetooth || s.Assignment != SpeakerAssignment.Off) };

        ToggleRunCommand = new RelayCommand(() => _ = ToggleRunAsync());
        AddBluetoothCommand = new RelayCommand(() => Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }));

        Apps.Add(new AppItem(AppItem.NoneKey, "Nothing"));
        Apps.Add(new AppItem(AppItem.EverythingKey, "Everything on this PC"));

        ToggleMasterMuteCommand = new RelayCommand(() => MasterMuted = !MasterMuted);
        _masterVolume = Math.Clamp(_settings.MasterVolume, 0, 100);
        _showAllOutputs = _settings.ShowAllOutputs;
        _muteLaptop = _settings.MuteLaptop;

        _meterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => TickMeters(), _ui);
        _appTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, async (_, _) => await RefreshAppsAsync(), _ui);
        _applyDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Normal, async (_, _) => { _applyDebounce.Stop(); await ApplyAsync(); }, _ui);
        _deviceDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Normal, async (_, _) => { _deviceDebounce.Stop(); await RefreshSpeakersAsync(); }, _ui);
        _saveDebounce = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => { _saveDebounce.Stop(); SaveNow(); }, _ui);
        _applyDebounce.Stop(); _deviceDebounce.Stop(); _saveDebounce.Stop();

        _devices.DevicesChanged += () => _ui.BeginInvoke(() => { _deviceDebounce.Stop(); _deviceDebounce.Start(); });
    }

    public async Task InitializeAsync()
    {
        await RefreshSpeakersAsync();
        await RefreshAppsAsync();
        SourceA.Selected = Apps.FirstOrDefault(a => a.Key == (_settings.SourceA ?? AppItem.NoneKey)) ?? Apps[0];
        SourceB.Selected = Apps.FirstOrDefault(a => a.Key == (_settings.SourceB ?? AppItem.NoneKey)) ?? Apps[0];
        _loading = false;
        UpdateStatus();
        RefreshPcDevice();
        StartRemote();
        _meterTimer.Start();
        _appTimer.Start();
    }

    // ---------- Apps ----------

    async Task RefreshAppsAsync()
    {
        List<AudioAppInfo> found;
        try { found = await Task.Run(_appService.GetApps); }
        catch { return; }

        bool pidChanged = false;
        var selectedKeys = Slots.Select(s => s.Selected?.Key).ToHashSet();
        // Keep remembered-but-closed apps in the list so a saved choice still shows.
        foreach (var key in new[] { _settings.SourceA, _settings.SourceB })
            if (_loading && key != null && key != AppItem.NoneKey && key != AppItem.EverythingKey) selectedKeys.Add(key);

        foreach (var info in found)
        {
            var item = Apps.FirstOrDefault(a => a.Key == info.Key);
            if (item == null)
            {
                item = new AppItem(info.Key, info.DisplayName);
                int index = 2;
                while (index < Apps.Count && string.Compare(Apps[index].DisplayName, info.DisplayName, StringComparison.OrdinalIgnoreCase) < 0) index++;
                Apps.Insert(index, item);
            }
            if (item.Pid != info.RootPid && selectedKeys.Contains(item.Key)) pidChanged = true;
            item.Pid = info.RootPid;
            item.IsPlaying = info.IsPlaying;
            item.DisplayName = info.DisplayName;
            item.Icon ??= info.Icon;
        }

        foreach (var item in Apps.Where(a => a.IsApp && found.All(f => f.Key != a.Key)).ToList())
        {
            if (selectedKeys.Contains(item.Key))
            {
                if (item.Pid != 0) pidChanged = true;
                item.Pid = 0;
                item.IsPlaying = false;
            }
            else Apps.Remove(item);
        }

        // Saved choice from last time that isn't running yet.
        if (_loading)
            foreach (var key in new[] { _settings.SourceA, _settings.SourceB })
                if (key != null && key != AppItem.NoneKey && key != AppItem.EverythingKey && Apps.All(a => a.Key != key))
                    Apps.Add(new AppItem(key, char.ToUpperInvariant(key[0]) + key[1..]));

        if (pidChanged && IsRunning) QueueApply();
        if (!_loading) UpdateStatus();
    }

    void OnSourceChanged()
    {
        if (_loading) return;
        QueueSave();
        if (IsRunning) QueueApply();
        UpdateStatus();
    }

    // ---------- Speakers ----------

    async Task RefreshSpeakersAsync()
    {
        List<SpeakerInfo> infos;
        try { infos = await Task.Run(_devices.GetSpeakers); }
        catch { return; }

        foreach (var info in infos)
        {
            var vm = AllSpeakers.FirstOrDefault(s => s.Id == info.Id);
            if (vm == null)
            {
                vm = new SpeakerViewModel(info.Id, OnSpeakerChanged, s => _ = ConnectAsync(s));
                bool wasLoading = _loading;
                _loading = true;
                if (_settings.Speakers.TryGetValue(info.Id, out var saved))
                {
                    vm.Assignment = saved.Assignment;
                    vm.Volume = saved.Volume;
                    vm.DelayMs = saved.DelayMs;
                }
                _loading = wasLoading;
                AllSpeakers.Add(vm);
            }
            vm.Name = info.Name;
            vm.IsBluetooth = info.IsBluetooth;
            vm.IsDefault = info.IsDefault;
            if (info.IsConnected && !vm.IsConnected) { vm.IsConnecting = false; vm.Error = null; }
            vm.IsConnected = info.IsConnected;
        }
        foreach (var gone in AllSpeakers.Where(s => infos.All(i => i.Id != s.Id)).ToList())
            AllSpeakers.Remove(gone);

        // Keep the list ordered: Bluetooth first, connected first, then by name.
        var ordered = AllSpeakers.OrderByDescending(s => s.IsBluetooth).ThenByDescending(s => s.IsConnected).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            int cur = AllSpeakers.IndexOf(ordered[i]);
            if (cur != i) AllSpeakers.Move(cur, i);
        }

        Speakers.Refresh();
        RaiseCounts();
        if (!_loading) RefreshPcDevice(); // the Windows default output may have changed
        if (IsRunning) QueueApply();
        if (!_loading) UpdateStatus();
    }

    void RaiseCounts()
    {
        Raise(nameof(HasNoSpeakers));
        Raise(nameof(ConnectedBluetoothCount));
    }

    void OnSpeakerChanged(SpeakerViewModel s, bool structural)
    {
        if (_loading) return;
        QueueSave();
        if (structural)
        {
            if (IsRunning) QueueApply();
            UpdateStatus();
        }
        else
        {
            _engine.SetLive(s.Id, EffectiveGain(s), (int)s.DelayMs);
        }
    }

    async Task ConnectAsync(SpeakerViewModel s)
    {
        s.Error = null;
        s.IsConnecting = true;
        bool sent = await Task.Run(() => BluetoothAudio.Reconnect(s.Id));
        if (!sent)
        {
            s.IsConnecting = false;
            s.Error = "Windows wouldn't connect it from here. Try Bluetooth settings.";
            return;
        }
        // Wait for Windows to report the speaker as connected (device notifications refresh the list).
        for (int i = 0; i < 40 && !s.IsConnected; i++) await Task.Delay(500);
        s.IsConnecting = false;
        if (!s.IsConnected)
            s.Error = "Couldn't reach it. Make sure it's on, nearby, and not connected to a phone.";
    }

    // ---------- Engine ----------

    async Task ToggleRunAsync()
    {
        if (IsRunning)
        {
            IsRunning = false;
            _applyDebounce.Stop();
            await _engine.StopAsync();
            foreach (var s in AllSpeakers) s.IsLive = false;
            foreach (var slot in Slots) { slot.Level = 0; slot.Error = null; }
            UpdateStatus();
        }
        else
        {
            IsRunning = true;
            await ApplyAsync();
        }
    }

    void QueueApply()
    {
        _applyDebounce.Stop();
        _applyDebounce.Start();
    }

    async Task ApplyAsync()
    {
        if (!IsRunning) return;
        if (_applying) { _applyAgain = true; return; }
        _applying = true;
        try
        {
            do
            {
                _applyAgain = false;
                var cfg = BuildConfig();
                await Task.Run(() => _engine.ApplyAsync(cfg));
                if (!IsRunning) { await _engine.StopAsync(); break; }
            } while (_applyAgain);
        }
        finally { _applying = false; }
        ReflectEngineState();
    }

    EngineConfig BuildConfig()
    {
        var cfg = new EngineConfig { MuteLaptop = MuteLaptop };
        foreach (var slot in Slots)
        {
            var app = slot.Selected;
            cfg.Sources[slot.Index] =
                app == null || app.IsNone ? null :
                app.IsEverything ? new SourceTarget(Environment.ProcessId, true) :
                app.Pid > 0 ? new SourceTarget(app.Pid, false) : null;
        }
        foreach (var s in AllSpeakers.Where(s => s.IsConnected && s.Assignment != SpeakerAssignment.Off))
            cfg.Speakers.Add(new SpeakerRoute(s.Id, s.Slots, EffectiveGain(s), (int)s.DelayMs));
        return cfg;
    }

    void ReflectEngineState()
    {
        foreach (var s in AllSpeakers)
        {
            s.IsLive = IsRunning && _engine.IsPlayingOn(s.Id);
            if (_engine.SpeakerErrors.TryGetValue(s.Id, out var err)) s.Error = "Couldn't play here: " + err;
            else if (s.IsLive || s.Assignment == SpeakerAssignment.Off) { if (!s.IsConnecting && s.IsConnected) s.Error = null; }
        }
        foreach (var slot in Slots) slot.Error = IsRunning ? _engine.SourceErrors[slot.Index] : null;
        UpdateStatus();
    }

    int _tick;
    void TickMeters()
    {
        TickRemote();
        foreach (var slot in Slots)
        {
            float peak = IsRunning ? _engine.TakePeak(slot.Index) : 0f;
            slot.Level = Math.Max(slot.Level * 0.86, Math.Min(1.0, peak));
        }
        // Every ~second, check for speakers that dropped out (e.g. walked out of range) and rewire.
        if (IsRunning && ++_tick % 30 == 0)
        {
            bool lost = AllSpeakers.Any(s => s.IsLive && !_engine.IsPlayingOn(s.Id));
            bool sourceDied = Slots.Any(sl => sl.HasApp && !_engine.IsCapturing(sl.Index) && sl.Selected!.IsRunning);
            if (lost || sourceDied) QueueApply();
            else ReflectEngineState();
        }
    }

    void UpdateStatus()
    {
        string Count(int n) => n == 1 ? "1 speaker" : $"{n} speakers";
        int routedA = AllSpeakers.Count(s => s.IsConnected && (s.Assignment is SpeakerAssignment.A or SpeakerAssignment.Both));
        int routedB = AllSpeakers.Count(s => s.IsConnected && (s.Assignment is SpeakerAssignment.B or SpeakerAssignment.Both));
        SourceA.Summary = SourceA.HasApp ? (routedA > 0 ? "→ " + Count(routedA) : "No speakers yet") : "";
        SourceB.Summary = SourceB.HasApp ? (routedB > 0 ? "→ " + Count(routedB) : "No speakers yet") : "";

        bool anySource = SourceA.HasApp || SourceB.HasApp;
        bool anyRoute = (SourceA.HasApp && routedA > 0) || (SourceB.HasApp && routedB > 0);
        var notRunningApp = Slots.FirstOrDefault(s => s.HasApp && !s.Selected!.IsRunning);

        StatusIsWarning = false;
        if (!IsRunning)
        {
            if (!anySource) Status = "Pick an app to play from.";
            else if (!anyRoute) Status = "Now choose which speakers should play it.";
            else Status = "Ready. Press Start to fill the house with sound.";
            return;
        }

        int live = AllSpeakers.Count(s => s.IsLive);
        var parts = new List<string>();
        if (SourceA.HasApp && routedA > 0) parts.Add($"{SourceA.Selected!.DisplayName} → {Count(routedA)}");
        if (SourceB.HasApp && routedB > 0) parts.Add($"{SourceB.Selected!.DisplayName} → {Count(routedB)}");
        if (notRunningApp != null)
        {
            Status = $"Waiting for {notRunningApp.Selected!.DisplayName} to open…";
            StatusIsWarning = true;
        }
        else if (parts.Count == 0)
        {
            Status = "Streaming, but no connected speaker is assigned yet.";
            StatusIsWarning = true;
        }
        else
        {
            Status = "Streaming  ·  " + string.Join("   ·   ", parts);
            StatusIsWarning = live == 0;
        }
    }

    // ---------- Settings ----------

    void QueueSave()
    {
        if (_loading) return;
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    void SaveNow()
    {
        _settings.SourceA = SourceA.Selected?.Key;
        _settings.SourceB = SourceB.Selected?.Key;
        _settings.MuteLaptop = MuteLaptop;
        _settings.ShowAllOutputs = ShowAllOutputs;
        _settings.MasterVolume = MasterVolume;
        foreach (var s in AllSpeakers)
            _settings.Speakers[s.Id] = new SpeakerSetting { Assignment = s.Assignment, Volume = s.Volume, DelayMs = (int)s.DelayMs };
        _settings.Save();
    }

    public void Dispose()
    {
        _meterTimer.Stop();
        _appTimer.Stop();
        if (!_loading) SaveNow();
        _remote?.Dispose();
        _engine.Dispose();
        _devices.Dispose();
        _pcDevice?.Dispose();
    }
}
