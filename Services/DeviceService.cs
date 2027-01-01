using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace FullHouseAudio.Services;

public sealed record SpeakerInfo(string Id, string Name, string Enumerator, bool IsBluetooth, bool IsConnected, bool IsDefault);

/// <summary>Lists playback devices and tells the UI when they come and go.</summary>
public sealed class DeviceService : IMMNotificationClient, IDisposable
{
    static readonly PropertyKey PKEY_Device_EnumeratorName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    readonly MMDeviceEnumerator _notifyEnumerator = new();
    public event Action? DevicesChanged;

    public DeviceService()
    {
        _notifyEnumerator.RegisterEndpointNotificationCallback(this);
    }

    public List<SpeakerInfo> GetSpeakers()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                defaultId = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
        }
        catch { }

        var list = new List<SpeakerInfo>();
        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active | DeviceState.Unplugged))
        {
            try
            {
                string name = SafeName(dev);
                string enumName = "";
                try { enumName = dev.Properties[PKEY_Device_EnumeratorName]?.Value as string ?? ""; } catch { }
                enumName = enumName.ToUpperInvariant();

                // Hands-free endpoints are low-quality phone-call audio; the music endpoint of the same device is listed separately.
                if (enumName == "BTHHFENUM" || name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)) continue;

                bool isBt = enumName.StartsWith("BTH");
                bool connected = dev.State == DeviceState.Active;
                list.Add(new SpeakerInfo(dev.ID, CleanName(name), enumName, isBt, connected, dev.ID == defaultId));
            }
            catch { }
            finally { dev.Dispose(); }
        }
        return list
            .OrderByDescending(s => s.IsBluetooth)
            .ThenByDescending(s => s.IsConnected)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string SafeName(MMDevice dev)
    {
        try { return dev.FriendlyName; } catch { return "Unknown device"; }
    }

    // "Headphones (WONDERBOOM)" -> "WONDERBOOM"; "Speakers (Realtek(R) Audio)" stays descriptive.
    static string CleanName(string name)
    {
        foreach (var prefix in new[] { "Headphones (", "Speakers (", "Speaker (", "Headset (" })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(")"))
            {
                string inner = name.Substring(prefix.Length, name.Length - prefix.Length - 1).Trim();
                if (inner.Contains("Realtek", StringComparison.OrdinalIgnoreCase) || inner.Contains("High Definition", StringComparison.OrdinalIgnoreCase))
                    return name;
                return inner;
            }
        }
        return name;
    }

    // IMMNotificationClient
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => DevicesChanged?.Invoke();
    public void OnDeviceAdded(string pwstrDeviceId) => DevicesChanged?.Invoke();
    public void OnDeviceRemoved(string deviceId) => DevicesChanged?.Invoke();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) DevicesChanged?.Invoke();
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _notifyEnumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        _notifyEnumerator.Dispose();
    }
}
