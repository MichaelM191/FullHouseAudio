using System;
using NAudio.Wave;

namespace FullHouseAudio.Audio;

/// <summary>
/// A per-speaker queue of captured audio. It keeps a steady fill level equal to a small
/// safety margin plus the speaker's sync delay, so speakers stay aligned even though each
/// Bluetooth device runs on its own clock.
/// </summary>
public sealed class SourceBuffer : ISampleProvider
{
    const int Rate = ProcessCapture.SampleRate;
    const int Ch = ProcessCapture.Channels;
    const int BaseMs = 40;    // safety margin against capture jitter
    const int SlackMs = 120;  // extra build-up tolerated before trimming back to the target

    readonly float[] _ring = new float[Rate * Ch * 3]; // 3 seconds
    readonly object _lock = new();
    int _read, _count, _target, _slack;
    bool _primed;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, Ch);

    public SourceBuffer(int delayMs)
    {
        _slack = MsToSamples(SlackMs);
        _target = MsToSamples(BaseMs + delayMs);
    }

    static int MsToSamples(int ms) => (int)((long)Rate * ms / 1000) * Ch;

    public void SetDelay(int delayMs)
    {
        lock (_lock)
        {
            int newTarget = MsToSamples(BaseMs + Math.Clamp(delayMs, 0, 1000));
            if (_primed)
            {
                if (_count < newTarget) InsertSilenceAtFront(newTarget - _count);
                else if (_count > newTarget + _slack / 2) Drop(_count - newTarget);
            }
            _target = newTarget;
        }
    }

    public void Write(float[] data, int count)
    {
        lock (_lock)
        {
            if (count > _ring.Length) { data.AsSpan(count - _ring.Length, _ring.Length).CopyTo(_ring); _read = 0; _count = _ring.Length; return; }
            if (_count + count > _ring.Length) Drop(_count + count - _ring.Length);

            int write = (_read + _count) % _ring.Length;
            int first = Math.Min(count, _ring.Length - write);
            Array.Copy(data, 0, _ring, write, first);
            if (count > first) Array.Copy(data, first, _ring, 0, count - first);
            _count += count;

            // The speaker is consuming slower than we capture (clock drift): trim back to the target.
            if (_primed && _count > _target + _slack) Drop(_count - _target);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (!_primed)
            {
                if (_count >= _target && _count > 0) _primed = true;
                else { Array.Clear(buffer, offset, count); return count; }
            }

            int take = Math.Min(count, _count);
            take -= take % Ch;
            int first = Math.Min(take, _ring.Length - _read);
            Array.Copy(_ring, _read, buffer, offset, first);
            if (take > first) Array.Copy(_ring, 0, buffer, offset + first, take - first);
            _read = (_read + take) % _ring.Length;
            _count -= take;

            if (take < count)
            {
                // Ran dry (app paused or stalled): output silence and re-prime to the same delay.
                Array.Clear(buffer, offset + take, count - take);
                _primed = false;
            }
            return count;
        }
    }

    void Drop(int samples)
    {
        samples = Math.Min(samples - samples % Ch, _count);
        _read = (_read + samples) % _ring.Length;
        _count -= samples;
    }

    void InsertSilenceAtFront(int samples)
    {
        samples -= samples % Ch;
        samples = Math.Min(samples, _ring.Length - _count);
        _read = (_read - samples + _ring.Length) % _ring.Length;
        for (int i = 0; i < samples; i++) _ring[(_read + i) % _ring.Length] = 0;
        _count += samples;
    }
}
