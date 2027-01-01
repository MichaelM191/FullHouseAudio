using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FullHouseAudio.Interop;
using NAudio.CoreAudioApi;

namespace FullHouseAudio.Services;

public sealed record AudioAppInfo(string Key, string DisplayName, int RootPid, string? ExePath, bool IsPlaying, ImageSource? Icon);

/// <summary>Finds the apps that currently have audio sessions (Spotify, Chrome, games…).</summary>
public sealed class AppSessionService
{
    readonly int _ownPid = Environment.ProcessId;
    readonly ConcurrentDictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, string> _nameCache = new(StringComparer.OrdinalIgnoreCase);

    public List<AudioAppInfo> GetApps()
    {
        var processes = SnapshotProcesses();
        var byRoot = new Dictionary<int, bool>(); // root pid -> playing

        using var enumerator = new MMDeviceEnumerator();
        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                var manager = dev.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    using var s = sessions[i];
                    int pid;
                    try { pid = (int)s.GetProcessID; } catch { continue; }
                    if (pid == 0 || s.IsSystemSoundsSession) continue;
                    if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                    int root = FindRoot(pid, processes);
                    if (root == _ownPid || pid == _ownPid) continue;
                    bool playing = s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                    byRoot[root] = (byRoot.TryGetValue(root, out var p) && p) || playing;
                }
            }
            catch { }
            finally { dev.Dispose(); }
        }

        var result = new Dictionary<string, AudioAppInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, playing) in byRoot)
        {
            if (!processes.TryGetValue(root, out var proc)) continue;
            string? path = GetProcessPath(root);
            string key = Path.GetFileNameWithoutExtension(proc.Name).ToLowerInvariant();
            string display = GetDisplayName(path, proc.Name);
            var icon = path != null ? _iconCache.GetOrAdd(path, LoadIcon) : null;
            var info = new AudioAppInfo(key, display, root, path, playing, icon);
            // Same app twice (rare): prefer the instance that is playing.
            if (!result.TryGetValue(key, out var existing) || (playing && !existing.IsPlaying))
                result[key] = info;
        }
        return result.Values.OrderByDescending(a => a.IsPlaying).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    readonly record struct ProcInfo(int ParentPid, string Name);

    static Dictionary<int, ProcInfo> SnapshotProcesses()
    {
        var map = new Dictionary<int, ProcInfo>();
        IntPtr snap = NativeMethods.CreateToolhelp32Snapshot(2 /*TH32CS_SNAPPROCESS*/, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new NativeMethods.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>() };
            if (NativeMethods.Process32FirstW(snap, ref e))
            {
                do { map[(int)e.th32ProcessID] = new ProcInfo((int)e.th32ParentProcessID, e.szExeFile); }
                while (NativeMethods.Process32NextW(snap, ref e));
            }
        }
        finally { NativeMethods.CloseHandle(snap); }
        return map;
    }

    // Browsers and Electron apps play audio from helper processes; capture from the top
    // process with the same name so the whole app (all tabs) is included.
    static int FindRoot(int pid, Dictionary<int, ProcInfo> map)
    {
        int cur = pid;
        for (int i = 0; i < 32; i++)
        {
            if (!map.TryGetValue(cur, out var me)) break;
            if (!map.TryGetValue(me.ParentPid, out var parent) || me.ParentPid == cur) break;
            if (!string.Equals(parent.Name, me.Name, StringComparison.OrdinalIgnoreCase)) break;
            cur = me.ParentPid;
        }
        return cur;
    }

    static string? GetProcessPath(int pid)
    {
        IntPtr h = NativeMethods.OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return NativeMethods.QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    string GetDisplayName(string? path, string exeName)
    {
        string fallback = Path.GetFileNameWithoutExtension(exeName);
        if (path == null) return Prettify(fallback);
        return _nameCache.GetOrAdd(path, p =>
        {
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(p).FileDescription?.Trim();
                if (!string.IsNullOrEmpty(desc) && desc.Length <= 40) return desc;
                var product = FileVersionInfo.GetVersionInfo(p).ProductName?.Trim();
                if (!string.IsNullOrEmpty(product) && product.Length <= 40) return product;
            }
            catch { }
            return Prettify(fallback);
        });
    }

    static string Prettify(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

    static ImageSource? LoadIcon(string path)
    {
        try
        {
            var info = new NativeMethods.SHFILEINFOW();
            NativeMethods.SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFOW>(), 0x100 /*SHGFI_ICON*/ | 0x0 /*LARGE*/);
            if (info.hIcon == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { NativeMethods.DestroyIcon(info.hIcon); }
        }
        catch { return null; }
    }
}
