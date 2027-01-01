using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FullHouseAudio.Audio;
using FullHouseAudio.Services;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FullHouseAudio;

/// <summary>
/// Developer check, run with: FullHouseAudio.exe --selftest &lt;pid&gt; &lt;output-file&gt;
/// Captures the given process, routes it to the "CABLE Input" virtual device and
/// records "CABLE Output" to confirm audio flows end to end.
/// </summary>
public static class SelfTest
{
    public static async Task RunAsync(string[] args)
    {
        var log = new StringBuilder();
        string outFile = args.Length > 2 ? args[2] : "selftest.txt";
        try
        {
            var devices = new DeviceService();
            log.AppendLine("== Speakers ==");
            foreach (var s in devices.GetSpeakers())
                log.AppendLine($"{(s.IsConnected ? "ON " : "off")} bt={s.IsBluetooth,-5} enum={s.Enumerator,-10} default={s.IsDefault,-5} {s.Name}");

            log.AppendLine("== Apps with audio ==");
            foreach (var a in new AppSessionService().GetApps())
                log.AppendLine($"{(a.IsPlaying ? "playing" : "idle   ")} pid={a.RootPid,-6} key={a.Key,-16} {a.DisplayName} icon={(a.Icon != null)}");

            // args[1]: a python script that plays a test tone. The laptop is muted while it runs,
            // which also proves per-app capture ignores the laptop's own volume/mute.
            if (args.Length > 1)
            {
                using var enumerator = new MMDeviceEnumerator();
                using var defaultDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                bool wasMuted = defaultDev.AudioEndpointVolume.Mute;
                defaultDev.AudioEndpointVolume.Mute = true;
                log.AppendLine($"Muted laptop default device '{defaultDev.FriendlyName}' for the test");
                var tone = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python", $"\"{args[1]}\"") { CreateNoWindow = true, UseShellExecute = false })!;
                await Task.Delay(1500);
                int pid = tone.Id;
                try
                {
                var cableIn = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).First(d => d.FriendlyName.StartsWith("CABLE Input"));
                var cableOut = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).First(d => d.FriendlyName.StartsWith("CABLE Output"));

                float recordedPeak = 0;
                using var rec = new WasapiCapture(cableOut, true, 20);
                rec.WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                long firstSignalTicks = 0;
                rec.DataAvailable += (_, e) =>
                {
                    for (int i = 0; i + 4 <= e.BytesRecorded; i += 4)
                    {
                        float v = Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                        if (v > recordedPeak) recordedPeak = v;
                        if (v > 0.01f && firstSignalTicks == 0) firstSignalTicks = Environment.TickCount64;
                    }
                };
                rec.StartRecording();

                using var engine = new AudioEngine();
                var cfg = new EngineConfig();
                cfg.Sources[0] = new SourceTarget(pid, false);
                cfg.Speakers.Add(new SpeakerRoute(cableIn.ID, new[] { 0 }, 1f, 0));
                long t0 = Environment.TickCount64;
                await engine.ApplyAsync(cfg);
                log.AppendLine($"Engine started in {Environment.TickCount64 - t0} ms; source error: {engine.SourceErrors[0] ?? "none"}; speaker errors: {string.Join(",", engine.SpeakerErrors.Values)}");

                float capturePeak = 0;
                for (int i = 0; i < 30; i++) { await Task.Delay(100); capturePeak = Math.Max(capturePeak, engine.TakePeak(0)); }
                log.AppendLine($"App capture peak: {capturePeak:0.000}");
                log.AppendLine($"Recorded on CABLE Output peak: {recordedPeak:0.000}; first signal after {(firstSignalTicks > 0 ? firstSignalTicks - t0 : -1)} ms");

                // Two sources on one speaker + live delay change must not throw.
                cfg.Sources[1] = new SourceTarget(Environment.ProcessId, true);
                cfg.Speakers[0] = new SpeakerRoute(cableIn.ID, new[] { 0, 1 }, 0.8f, 150);
                await engine.ApplyAsync(cfg);
                engine.SetLive(cableIn.ID, 0.5f, 300);
                await Task.Delay(1000);
                log.AppendLine($"Both sources: everything-capture error: {engine.SourceErrors[1] ?? "none"}; playing: {engine.IsPlayingOn(cableIn.ID)}");
                await engine.StopAsync();
                rec.StopRecording();
                log.AppendLine("Stopped cleanly.");
                }
                finally
                {
                    try { tone.Kill(); } catch { }
                    defaultDev.AudioEndpointVolume.Mute = wasMuted;
                }
            }
        }
        catch (Exception ex)
        {
            log.AppendLine("FAILED: " + ex);
        }
        File.WriteAllText(outFile, log.ToString());
    }
}
