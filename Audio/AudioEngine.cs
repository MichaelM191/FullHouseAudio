using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;

namespace FullHouseAudio.Audio;

/// <summary>What to capture for a source slot: one app's process tree, or everything except this app.</summary>
public sealed record SourceTarget(int Pid, bool Exclude);

public sealed record SpeakerRoute(string DeviceId, int[] Slots, float Volume, int DelayMs);

public sealed class EngineConfig
{
    public SourceTarget?[] Sources { get; } = new SourceTarget?[2];
    public List<SpeakerRoute> Speakers { get; } = new();
    public bool MuteLaptop { get; set; }
}

/// <summary>Owns the running captures (up to two apps) and the speaker outputs, and rewires them on demand.</summary>
public sealed class AudioEngine : IDisposable
{
    public const int SlotCount = 2;

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ProcessCapture?[] _captures = new ProcessCapture?[SlotCount];
    readonly SourceTarget?[] _targets = new SourceTarget?[SlotCount];
    readonly ConcurrentDictionary<string, SpeakerOutput> _outputs = new();

    string? _mutedDeviceId;
    bool _previousMute;

    public string?[] SourceErrors { get; } = new string?[SlotCount];
    public ConcurrentDictionary<string, string> SpeakerErrors { get; } = new();

    public bool IsPlayingOn(string deviceId) => _outputs.TryGetValue(deviceId, out var o) && !o.Faulted;
    public bool IsCapturing(int slot) => _captures[slot] != null;
    public float TakePeak(int slot) => _captures[slot]?.TakePeak() ?? 0f;

    public async Task ApplyAsync(EngineConfig cfg)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 1. Sources: (re)start captures whose target changed or died.
            for (int slot = 0; slot < SlotCount; slot++)
            {
                var want = cfg.Sources[slot];
                bool dead = _captures[slot]?.Error != null;
                if (want == _targets[slot] && !dead && (want == null) == (_captures[slot] == null)) continue;

                if (_captures[slot] is { } old)
                {
                    foreach (var o in _outputs.Values) o.RemoveSource(slot);
                    old.Dispose();
                    _captures[slot] = null;
                }
                _targets[slot] = null;
                SourceErrors[slot] = dead ? "The app stopped sending audio." : null;

                if (want != null)
                {
                    try
                    {
                        _captures[slot] = await ProcessCapture.StartAsync(want.Pid, want.Exclude).ConfigureAwait(false);
                        _targets[slot] = want;
                        SourceErrors[slot] = null;
                    }
                    catch (Exception ex)
                    {
                        SourceErrors[slot] = "Couldn't listen to this app: " + ex.Message;
                    }
                }
            }

            // 2. Speakers: only those routed to a source that is actually running.
            var desired = cfg.Speakers
                .Where(s => s.Slots.Any(sl => _captures[sl] != null))
                .GroupBy(s => s.DeviceId).ToDictionary(g => g.Key, g => g.First());

            foreach (var (id, output) in _outputs.ToArray())
            {
                if (desired.ContainsKey(id) && !output.Faulted) continue;
                if (output.Faulted) SpeakerErrors[id] = output.Error ?? "The speaker stopped responding.";
                _outputs.TryRemove(id, out _);
                output.Dispose();
            }

            foreach (var route in desired.Values)
            {
                if (!_outputs.TryGetValue(route.DeviceId, out var output))
                {
                    try
                    {
                        output = await Task.Run(() => new SpeakerOutput(route.DeviceId, route.Volume, route.DelayMs)).ConfigureAwait(false);
                        _outputs[route.DeviceId] = output;
                        SpeakerErrors.TryRemove(route.DeviceId, out _);
                    }
                    catch (Exception ex)
                    {
                        SpeakerErrors[route.DeviceId] = ex.Message;
                        continue;
                    }
                }
                output.SetVolume(route.Volume);
                output.SetDelay(route.DelayMs);
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    bool want = route.Slots.Contains(slot) && _captures[slot] != null;
                    if (want && !output.HasSlot(slot)) output.AddSource(slot, _captures[slot]!);
                    else if (!want && output.HasSlot(slot)) output.RemoveSource(slot);
                }
            }

            UpdateLaptopMute(cfg.MuteLaptop && !_outputs.IsEmpty);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Volume and delay changes apply instantly, without rewiring anything.</summary>
    public void SetLive(string deviceId, float volume, int delayMs)
    {
        if (_outputs.TryGetValue(deviceId, out var o))
        {
            o.SetVolume(volume);
            o.SetDelay(delayMs);
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { StopAllUnlocked(); }
        finally { _gate.Release(); }
    }

    void StopAllUnlocked()
    {
        foreach (var o in _outputs.Values) o.Dispose();
        _outputs.Clear();
        for (int i = 0; i < SlotCount; i++)
        {
            _captures[i]?.Dispose();
            _captures[i] = null;
            _targets[i] = null;
            SourceErrors[i] = null;
        }
        SpeakerErrors.Clear();
        UpdateLaptopMute(false);
    }

    // Silences the laptop's own speakers while streaming, so the house speakers are the only sound.
    // Per-app capture happens before the device volume, so muting here doesn't affect what we send.
    void UpdateLaptopMute(bool want)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (_mutedDeviceId != null && (!want || _outputs.ContainsKey(_mutedDeviceId)))
            {
                using var dev = enumerator.GetDevice(_mutedDeviceId);
                dev.AudioEndpointVolume.Mute = _previousMute;
                _mutedDeviceId = null;
            }
            if (want && _mutedDeviceId == null && enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            {
                using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (_outputs.ContainsKey(dev.ID)) return;
                _previousMute = dev.AudioEndpointVolume.Mute;
                dev.AudioEndpointVolume.Mute = true;
                _mutedDeviceId = dev.ID;
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _gate.Wait(2000);
        StopAllUnlocked();
    }
}
