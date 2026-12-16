using Gruby.Core.Audio;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Gruby.Windows.Audio;

internal static class AudioDevices
{
    public static IReadOnlyList<AudioDevice> List(DataFlow flow)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            string? def = null;
            try { def = en.GetDefaultAudioEndpoint(flow, Role.Communications).ID; } catch { }
            return en.EnumerateAudioEndPoints(flow, DeviceState.Active).Select(d => new AudioDevice(d.ID, d.FriendlyName, d.ID == def)).ToList();
        }
        catch (Exception ex)
        {
            Log.Warn("audio", "Device enumeration failed: " + ex.Message);
            return Array.Empty<AudioDevice>();
        }
    }

    public static MMDevice Resolve(MMDeviceEnumerator en, DataFlow flow, string? id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            try
            {
                var d = en.GetDevice(id);
                if (d.State == DeviceState.Active) return d;
            }
            catch { }
            Log.Warn("audio", "Configured device unavailable; using the default device.");
        }
        return en.GetDefaultAudioEndpoint(flow, flow == DataFlow.Capture ? Role.Communications : Role.Multimedia);
    }
}

/// <summary>
/// Microphone capture (WASAPI shared, event-driven) → mono → 16 kHz PCM16 in 20 ms frames.
/// Recovers automatically when the device disappears or the default device changes.
/// </summary>
public sealed class WasapiMicrophone : IAudioInput, IMMNotificationClient
{
    private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");
    private readonly MMDeviceEnumerator _enumerator = new();
    private WasapiCapture? _capture;
    private StreamingResampler? _resampler;
    private readonly List<float> _frame = new(640);
    private string? _requestedId;
    private string? _activeId;
    private volatile bool _wantRunning;
    private int _restartScheduled;
    private const int FrameSamples = 320; // 20 ms @ 16 kHz

    public event Action<byte[]>? Frame;
    public event Action<string>? DeviceLost;
    public bool IsRunning => _capture is not null;

    public WasapiMicrophone()
    {
        try { _enumerator.RegisterEndpointNotificationCallback(this); } catch (Exception ex) { Log.Warn("audio", "No device notifications: " + ex.Message); }
    }

    public IReadOnlyList<AudioDevice> Devices() => AudioDevices.List(DataFlow.Capture);

    public void Start(string? deviceId)
    {
        _requestedId = deviceId;
        _wantRunning = true;
        StartCore();
    }

    private void StartCore()
    {
        StopCore();
        var device = AudioDevices.Resolve(_enumerator, DataFlow.Capture, _requestedId);
        _activeId = device.ID;
        var cap = new WasapiCapture(device, true, 40);
        var fmt = cap.WaveFormat;
        _resampler = new StreamingResampler(fmt.SampleRate, 16000);
        cap.DataAvailable += (_, e) => OnData(e.Buffer, e.BytesRecorded, fmt);
        cap.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null)
            {
                Log.Warn("audio", "Microphone stopped: " + e.Exception.Message);
                DeviceLost?.Invoke(e.Exception.Message);
                ScheduleRestart();
            }
        };
        cap.StartRecording();
        _capture = cap;
        Log.Info("audio", $"Microphone started: {device.FriendlyName} ({fmt.SampleRate} Hz, {fmt.Channels} ch, {fmt.BitsPerSample}-bit)");
    }

    private void OnData(byte[] buffer, int count, WaveFormat fmt)
    {
        if (count <= 0) return;
        int ch = fmt.Channels, bps = fmt.BitsPerSample / 8;
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt is WaveFormatExtensible ext && ext.SubFormat == FloatSubtype && bps == 4);
        int frames = count / (bps * ch);
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++)
            {
                int o = (i * ch + c) * bps;
                sum += bps switch
                {
                    4 when isFloat => BitConverter.ToSingle(buffer, o),
                    4 => BitConverter.ToInt32(buffer, o) / 2147483648f,
                    3 => ((buffer[o] << 8 | buffer[o + 1] << 16 | buffer[o + 2] << 24) >> 8) / 8388608f,
                    2 => BitConverter.ToInt16(buffer, o) / 32768f,
                    _ => 0,
                };
            }
            mono[i] = sum / ch;
        }
        var resampled = _resampler!.Process(mono);
        foreach (var s in resampled)
        {
            _frame.Add(s);
            if (_frame.Count == FrameSamples)
            {
                var bytes = Pcm.FloatToPcm16(_frame.ToArray());
                _frame.Clear();
                try { Frame?.Invoke(bytes); } catch (Exception ex) { Log.Error("audio", "Frame handler failed", ex); }
            }
        }
    }

    private void ScheduleRestart()
    {
        if (!_wantRunning || Interlocked.Exchange(ref _restartScheduled, 1) == 1) return;
        Task.Run(async () =>
        {
            var delay = 500;
            while (_wantRunning)
            {
                await Task.Delay(delay);
                try { StartCore(); Log.Info("audio", "Microphone recovered."); break; }
                catch (Exception ex) { Log.Warn("audio", "Microphone restart failed: " + ex.Message); delay = Math.Min(delay * 2, 10_000); }
            }
            Interlocked.Exchange(ref _restartScheduled, 0);
        });
    }

    public void Stop()
    {
        _wantRunning = false;
        StopCore();
    }

    private void StopCore()
    {
        var c = _capture;
        _capture = null;
        if (c is null) return;
        try { c.StopRecording(); } catch { }
        try { c.Dispose(); } catch { }
        _frame.Clear();
    }

    // IMMNotificationClient ---------------------------------------------------------------
    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (deviceId == _activeId && newState != DeviceState.Active) { DeviceLost?.Invoke("device disconnected"); ScheduleRestart(); }
    }
    public void OnDeviceAdded(string pwstrDeviceId) { if (_wantRunning && pwstrDeviceId == _requestedId && pwstrDeviceId != _activeId) ScheduleRestart(); }
    public void OnDeviceRemoved(string deviceId) { if (deviceId == _activeId) ScheduleRestart(); }
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Capture && role == Role.Communications && string.IsNullOrEmpty(_requestedId) && _wantRunning && defaultDeviceId != _activeId)
            ScheduleRestart();
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        Stop();
        try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
        _enumerator.Dispose();
    }
}

/// <summary>
/// Low-latency playback of Gemini's 24 kHz mono PCM through WASAPI (shared, event-driven, ~60 ms buffer).
/// Resamples to the device mix format, meters the output level (for the echo gate and the speaking animation),
/// and reports when the queue drains.
/// </summary>
public sealed class WasapiSpeaker : IAudioOutput
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private WasapiOut? _out;
    private BufferedWaveProvider? _buffer;
    private MeteringSampleProvider? _meter;
    private bool _wasPlaying;

    public event Action? PlaybackStarted;
    public event Action? PlaybackDrained;
    public bool IsPlaying => (_buffer?.BufferedBytes ?? 0) > 0 || (_meter is not null && Environment.TickCount64 - _meter.LastNonSilentTick < 120);
    public TimeSpan Buffered => _buffer?.BufferedDuration ?? TimeSpan.Zero;
    public float CurrentLevel => _meter?.Level ?? 0;

    public IReadOnlyList<AudioDevice> Devices() => AudioDevices.List(DataFlow.Render);

    public void Start(string? deviceId)
    {
        if (_out is not null) return;
        var device = AudioDevices.Resolve(_enumerator, DataFlow.Render, deviceId);
        var mix = device.AudioClient.MixFormat;
        _buffer = new BufferedWaveProvider(new WaveFormat(24000, 16, 1))
        {
            BufferDuration = TimeSpan.FromSeconds(180),
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
        ISampleProvider chain = _buffer.ToSampleProvider();
        _meter = new MeteringSampleProvider(chain, () => _buffer.BufferedBytes > 0);
        chain = _meter;
        if (mix.SampleRate != 24000) chain = new WdlResamplingSampleProvider(chain, mix.SampleRate);
        if (mix.Channels > 1) chain = new MonoToMultiChannel(chain, mix.Channels);
        _out = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
        _out.Init(chain);
        _out.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is not null)
            {
                Log.Warn("audio", "Speaker stopped: " + e.Exception.Message);
                var id = deviceId;
                Stop();
                Task.Delay(500).ContinueWith(_ => { try { Start(id); } catch (Exception ex) { Log.Error("audio", "Speaker restart failed", ex); } });
            }
        };
        _meter.Drained += () =>
        {
            if (_wasPlaying) { _wasPlaying = false; ThreadPool.QueueUserWorkItem(_ => PlaybackDrained?.Invoke()); }
        };
        _out.Play();
        Log.Info("audio", $"Speaker started: {device.FriendlyName} ({mix.SampleRate} Hz, {mix.Channels} ch)");
    }

    public void Enqueue(byte[] pcm24k)
    {
        if (_buffer is null) return;
        if (!_wasPlaying) { _wasPlaying = true; PlaybackStarted?.Invoke(); }
        _buffer.AddSamples(pcm24k, 0, pcm24k.Length);
    }

    public void Clear() => _buffer?.ClearBuffer();

    public void Stop()
    {
        var o = _out;
        _out = null;
        if (o is null) return;
        try { o.Stop(); } catch { }
        try { o.Dispose(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _enumerator.Dispose();
    }

    private sealed class MeteringSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private readonly Func<bool> _hasData;
        public float Level { get; private set; }
        public long LastNonSilentTick { get; private set; }
        public event Action? Drained;
        private bool _had;
        public MeteringSampleProvider(ISampleProvider src, Func<bool> hasData) { _src = src; _hasData = hasData; }
        public WaveFormat WaveFormat => _src.WaveFormat;
        public int Read(float[] buffer, int offset, int count)
        {
            bool had = _hasData();
            int n = _src.Read(buffer, offset, count);
            double sum = 0;
            for (int i = 0; i < n; i++) sum += buffer[offset + i] * buffer[offset + i];
            Level = n > 0 ? (float)Math.Sqrt(sum / n) : 0;
            if (Level > 0.001f) LastNonSilentTick = Environment.TickCount64;
            if (_had && !had) Drained?.Invoke();
            _had = had;
            return n;
        }
    }

    private sealed class MonoToMultiChannel : ISampleProvider
    {
        private readonly ISampleProvider _src;
        private float[] _tmp = Array.Empty<float>();
        public WaveFormat WaveFormat { get; }
        public MonoToMultiChannel(ISampleProvider src, int channels)
        {
            _src = src;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(src.WaveFormat.SampleRate, channels);
        }
        public int Read(float[] buffer, int offset, int count)
        {
            int ch = WaveFormat.Channels;
            int frames = count / ch;
            if (_tmp.Length < frames) _tmp = new float[frames];
            int n = _src.Read(_tmp, 0, frames);
            for (int i = 0; i < n; i++)
                for (int c = 0; c < ch; c++) buffer[offset + i * ch + c] = _tmp[i];
            return n * ch;
        }
    }
}
