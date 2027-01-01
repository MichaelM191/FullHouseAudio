using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace FullHouseAudio.Audio;

/// <summary>Plays a mix of one or two sources on one speaker, with its own volume and sync delay.</summary>
public sealed class SpeakerOutput : IDisposable
{
    readonly MMDevice _device;
    readonly WasapiOut _out;
    readonly MixingSampleProvider _mixer;
    readonly VolumeSampleProvider _volume;
    readonly Dictionary<int, (SourceBuffer Buffer, ProcessCapture Capture)> _inputs = new();
    int _delayMs;

    public string DeviceId { get; }
    public bool Faulted { get; private set; }
    public string? Error { get; private set; }
    public IReadOnlyCollection<int> Slots => _inputs.Keys;

    public SpeakerOutput(string deviceId, float volume, int delayMs)
    {
        DeviceId = deviceId;
        _delayMs = delayMs;
        using (var enumerator = new MMDeviceEnumerator())
            _device = enumerator.GetDevice(deviceId);

        _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(ProcessCapture.SampleRate, ProcessCapture.Channels)) { ReadFully = true };
        _volume = new VolumeSampleProvider(_mixer) { Volume = volume };

        // Match the speaker's own mix format exactly, which shared mode always accepts.
        var mix = _device.AudioClient.MixFormat;
        ISampleProvider chain = _volume;
        if (mix.SampleRate != ProcessCapture.SampleRate)
            chain = new WdlResamplingSampleProvider(chain, mix.SampleRate);
        if (mix.Channels == 1)
            chain = new StereoToMonoSampleProvider(chain);
        else if (mix.Channels > 2)
            chain = new MultiplexingSampleProvider(new[] { chain }, mix.Channels);

        _out = new WasapiOut(_device, AudioClientShareMode.Shared, true, 60);
        _out.PlaybackStopped += (_, e) =>
        {
            Faulted = true;
            Error = e.Exception?.Message;
        };
        _out.Init(new MixFormatProvider(chain, mix));
        _out.Play();
    }

    public bool HasSlot(int slot) => _inputs.ContainsKey(slot);

    public void AddSource(int slot, ProcessCapture capture)
    {
        if (_inputs.ContainsKey(slot)) return;
        var buffer = new SourceBuffer(_delayMs);
        _mixer.AddMixerInput(buffer);
        capture.Subscribe(buffer);
        _inputs[slot] = (buffer, capture);
    }

    public void RemoveSource(int slot)
    {
        if (!_inputs.Remove(slot, out var input)) return;
        input.Capture.Unsubscribe(input.Buffer);
        _mixer.RemoveMixerInput(input.Buffer);
    }

    public void SetVolume(float volume) => _volume.Volume = Math.Clamp(volume, 0f, 1f);

    public void SetDelay(int delayMs)
    {
        _delayMs = delayMs;
        foreach (var input in _inputs.Values) input.Buffer.SetDelay(delayMs);
    }

    public void Dispose()
    {
        foreach (var slot in new List<int>(_inputs.Keys)) RemoveSource(slot);
        try { _out.Stop(); } catch { }
        try { _out.Dispose(); } catch { }
        _device.Dispose();
    }

    /// <summary>Feeds float samples to WASAPI using the device's mix format (float32 or PCM16).</summary>
    sealed class MixFormatProvider : IWaveProvider
    {
        readonly ISampleProvider _source;
        static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
        float[] _floats = Array.Empty<float>();

        public MixFormatProvider(ISampleProvider source, WaveFormat mix)
        {
            _source = source;
            bool isFloat = mix.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (mix is WaveFormatExtensible ext && ext.SubFormat == FloatSubFormat);
            if (isFloat && mix.BitsPerSample == 32) WaveFormat = mix;              // the usual case
            else if (!isFloat && mix.BitsPerSample == 16) WaveFormat = mix;        // PCM16 devices
            else WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(byte[] buffer, int offset, int count)
        {
            int bytesPerSample = WaveFormat.BitsPerSample / 8;
            int samples = count / bytesPerSample;
            if (_floats.Length < samples) _floats = new float[samples];
            int read = _source.Read(_floats, 0, samples);
            if (bytesPerSample == 4)
                Buffer.BlockCopy(_floats, 0, buffer, offset, read * 4);
            else
            {
                for (int i = 0; i < read; i++)
                {
                    short v = (short)(Math.Clamp(_floats[i], -1f, 1f) * 32767);
                    buffer[offset + i * 2] = (byte)v;
                    buffer[offset + i * 2 + 1] = (byte)(v >> 8);
                }
            }
            return read * bytesPerSample;
        }
    }
}
