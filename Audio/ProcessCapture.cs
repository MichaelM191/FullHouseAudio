using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FullHouseAudio.Interop;

namespace FullHouseAudio.Audio;

/// <summary>
/// Captures the sound of a single app (its whole process tree), or of everything
/// except this app, using Windows' per-process loopback. Output is 48 kHz stereo float.
/// </summary>
public sealed class ProcessCapture : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;

    readonly IAudioClientRaw _client;
    readonly IAudioCaptureClientRaw _capture;
    readonly bool _isFloat;
    readonly AutoResetEvent _event = new(false);
    readonly Thread _thread;
    volatile bool _running = true;

    readonly object _subLock = new();
    SourceBuffer[] _subscribers = Array.Empty<SourceBuffer>();

    float _peak;
    /// <summary>Recent peak level 0..1, for the UI meter.</summary>
    public float TakePeak() { float p = _peak; _peak = 0; return p; }
    public string? Error { get; private set; }

    ProcessCapture(IAudioClientRaw client, IAudioCaptureClientRaw capture, bool isFloat)
    {
        _client = client;
        _capture = capture;
        _isFloat = isFloat;
        Marshal.ThrowExceptionForHR(_client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle()));
        Marshal.ThrowExceptionForHR(_client.Start());
        _thread = new Thread(Loop) { IsBackground = true, Name = "Capture", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public static async Task<ProcessCapture> StartAsync(int processId, bool excludeTree)
    {
        return await Task.Run(async () =>
        {
            // Prefer 32-bit float; fall back to 16-bit PCM on systems that refuse it.
            foreach (bool useFloat in new[] { true, false })
            {
                var client = await NativeAudio.ActivateProcessLoopbackAsync(processId, excludeTree).ConfigureAwait(false);
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = (ushort)(useFloat ? 3 : 1),
                    nChannels = Channels,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = (ushort)(useFloat ? 32 : 16),
                };
                fmt.nBlockAlign = (ushort)(fmt.nChannels * fmt.wBitsPerSample / 8);
                fmt.nAvgBytesPerSec = fmt.nSamplesPerSec * fmt.nBlockAlign;

                int hr = client.Initialize(NativeAudio.AUDCLNT_SHAREMODE_SHARED,
                    NativeAudio.AUDCLNT_STREAMFLAGS_LOOPBACK | NativeAudio.AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                    NativeAudio.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | NativeAudio.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    2_000_000, 0, ref fmt, IntPtr.Zero);
                if (hr < 0)
                {
                    Marshal.ReleaseComObject(client);
                    if (useFloat) continue;
                    Marshal.ThrowExceptionForHR(hr);
                }

                var iid = typeof(IAudioCaptureClientRaw).GUID;
                Marshal.ThrowExceptionForHR(client.GetService(ref iid, out object svc));
                return new ProcessCapture(client, (IAudioCaptureClientRaw)svc, useFloat);
            }
            throw new InvalidOperationException("Could not start app capture.");
        }).ConfigureAwait(false);
    }

    public void Subscribe(SourceBuffer buffer)
    {
        lock (_subLock)
        {
            var arr = new SourceBuffer[_subscribers.Length + 1];
            _subscribers.CopyTo(arr, 0);
            arr[^1] = buffer;
            _subscribers = arr;
        }
    }

    public void Unsubscribe(SourceBuffer buffer)
    {
        lock (_subLock) _subscribers = Array.FindAll(_subscribers, b => b != buffer);
    }

    void Loop()
    {
        float[] samples = new float[SampleRate * Channels];
        short[] pcm = new short[SampleRate * Channels];
        try
        {
            while (_running)
            {
                _event.WaitOne(50);
                while (_running)
                {
                    int hr = _capture.GetNextPacketSize(out uint packet);
                    if (hr < 0) throw Marshal.GetExceptionForHR(hr)!;
                    if (packet == 0) break;

                    hr = _capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                    if (hr < 0) throw Marshal.GetExceptionForHR(hr)!;
                    int count = (int)frames * Channels;
                    if (count > samples.Length) { samples = new float[count]; pcm = new short[count]; }

                    if ((flags & NativeAudio.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero)
                        Array.Clear(samples, 0, count);
                    else if (_isFloat)
                        Marshal.Copy(data, samples, 0, count);
                    else
                    {
                        Marshal.Copy(data, pcm, 0, count);
                        for (int i = 0; i < count; i++) samples[i] = pcm[i] / 32768f;
                    }
                    _capture.ReleaseBuffer(frames);

                    float peak = 0;
                    for (int i = 0; i < count; i++) { float a = Math.Abs(samples[i]); if (a > peak) peak = a; }
                    if (peak > _peak) _peak = peak;

                    var subs = _subscribers;
                    foreach (var s in subs) s.Write(samples, count);
                }
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    public void Dispose()
    {
        _running = false;
        _event.Set();
        _thread.Join(500);
        try { _client.Stop(); } catch { }
        try { Marshal.ReleaseComObject(_capture); } catch { }
        try { Marshal.ReleaseComObject(_client); } catch { }
        _event.Dispose();
    }
}
