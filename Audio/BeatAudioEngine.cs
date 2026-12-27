using System.Diagnostics;
using System.Runtime.InteropServices;
using OsuBeatHitsound.Models;

namespace OsuBeatHitsound.Audio;

/// <summary>
/// Deterministic, allocation-free sample-accurate hitsound scheduler and 64-voice stereo mixer.
/// Can be driven by WASAPI or directly in unit/self-tests.
/// </summary>
public sealed class BeatMixer
{
    private const int MaxVoices = 64;
    private const double SeekBackToleranceMs = 5.0;
    private const double MetronomeIntervalSec = 0.5; // 120 BPM

    private struct Voice
    {
        public float[] Buffer;
        public int PositionFrames;
        public int StartOffsetFrames;
        public float Gain;
        public bool Active;
    }

    private readonly Voice[] _voices = new Voice[MaxVoices];
    private int _lastGeneration = -1;
    private ParsedBeatmap? _lastMap;
    private int _nextEventIndex;
    private bool _wasPlaying;

    // Preview queue (lock-free single-slot mask)
    private int _pendingPreviewMask;

    // Metronome state (sample-clock driven for exact host timestamp correlation)
    private int _metronomeActive;
    private long _metronomeSampleCounter;
    private int _metronomeBeatNumber;
    private long _lastMetronomeBeatHostTicks;
    private long _lastTriggerHostTicks;

    public bool IsMetronomeActive => Volatile.Read(ref _metronomeActive) != 0;

    public void SetMetronomeActive(bool active)
    {
        if (active)
        {
            _metronomeSampleCounter = 0;
            _metronomeBeatNumber = 0;
            Volatile.Write(ref _metronomeActive, 1);
        }
        else
        {
            Volatile.Write(ref _metronomeActive, 0);
        }
    }

    public double LastMetronomeBeatHostMs =>
        Volatile.Read(ref _lastMetronomeBeatHostTicks) * 1000.0 / Stopwatch.Frequency;

    public double LastTriggerHostMs =>
        Volatile.Read(ref _lastTriggerHostTicks) * 1000.0 / Stopwatch.Frequency;

    public void TriggerPreview(HitSoundMask mask)
    {
        if (mask == HitSoundMask.None) mask = HitSoundMask.Normal;
        Interlocked.Or(ref _pendingPreviewMask, (int)mask);
    }

    public void ResetState()
    {
        for (int i = 0; i < MaxVoices; i++)
            _voices[i].Active = false;
        _lastGeneration = -1;
        _lastMap = null;
        _nextEventIndex = 0;
        _wasPlaying = false;
    }

    public void RenderBlock(
        double bufStartHostMs,
        int framesToWrite,
        int sampleRate,
        Span<float> stereoOut,
        SyncSnapshot sync,
        ParsedBeatmap? map,
        SoundBank bank,
        AppSettings settings,
        out int triggeredCount)
    {
        triggeredCount = 0;
        if (framesToWrite <= 0 || stereoOut.Length < framesToWrite * 2)
            return;

        stereoOut[..(framesToWrite * 2)].Clear();

        // Snapshot settings once for the entire block.
        bool enabled = settings.Enabled;
        float masterVol = settings.MasterVolume;
        double readAheadMs = settings.ReadAheadMs;
        bool uniformTick = settings.UniformTickMode;
        bool playRepeats = settings.PlaySliderRepeats;
        bool playTails = settings.PlaySliderTails;
        bool playTicks = settings.PlaySliderTicks;
        bool playLnReleases = settings.PlayManiaLnReleases;

        // Handle manual one-shot preview requests.
        int previewRaw = Interlocked.Exchange(ref _pendingPreviewMask, 0);
        if (previewRaw != 0)
        {
            SpawnEventSamples((HitSoundMask)previewRaw, SampleSet.Normal, SampleSet.Normal, HitEventKind.Note, 1.0f, 0, bank, false);
            triggeredCount++;
        }

        // Calibration metronome mode (runs independently of beatmap sync).
        if (Volatile.Read(ref _metronomeActive) != 0)
        {
            int beatPeriodFrames = Math.Max(1, (int)Math.Round(MetronomeIntervalSec * sampleRate));
            for (int f = 0; f < framesToWrite; f++)
            {
                if (_metronomeSampleCounter % beatPeriodFrames == 0)
                {
                    bool accent = (_metronomeBeatNumber % 4) == 0;
                    _metronomeBeatNumber++;
                    SpawnVoice(accent ? bank.MetronomeAccent : bank.MetronomeBeat, 1.0f, f);
                    double beatHostMs = bufStartHostMs + (f * 1000.0 / sampleRate);
                    long beatTicks = (long)(beatHostMs * Stopwatch.Frequency / 1000.0);
                    Volatile.Write(ref _lastMetronomeBeatHostTicks, beatTicks);
                    Volatile.Write(ref _lastTriggerHostTicks, beatTicks);
                    triggeredCount++;
                }
                _metronomeSampleCounter++;
            }
        }

        // Schedule beatmap hitsounds.
        if (enabled && sync.IsPlaying && map is not null && map.Events.Length > 0)
        {
            double rate = sync.Rate > 0.01 ? sync.Rate : 1.0;
            double framesPerSongMs = (sampleRate / 1000.0) / rate;
            double bufDurationMs = (framesToWrite * 1000.0 / sampleRate) * rate;
            double songStartMs = sync.PredictSongMs(bufStartHostMs) + readAheadMs;
            double songEndMs = songStartMs + bufDurationMs;

            var events = map.Events;

            if (!ReferenceEquals(map, _lastMap) || sync.Generation != _lastGeneration || !_wasPlaying)
            {
                _lastMap = map;
                _lastGeneration = sync.Generation;
                _wasPlaying = true;
                _nextEventIndex = LowerBound(events, songStartMs - SeekBackToleranceMs);
            }

            while (_nextEventIndex < events.Length)
            {
                ref readonly var ev = ref events[_nextEventIndex];
                if (ev.TimeMs >= songEndMs)
                    break;

                _nextEventIndex++;

                if (ev.TimeMs < songStartMs - SeekBackToleranceMs)
                    continue;

                if (!ShouldPlayKind(ev.Kind, playRepeats, playTails, playTicks, playLnReleases))
                    continue;

                int startFrame = (int)Math.Round((ev.TimeMs - songStartMs) * framesPerSongMs);
                if (startFrame < 0) startFrame = 0;
                if (startFrame >= framesToWrite) startFrame = framesToWrite - 1;

                SpawnEventSamples(ev.SoundMask, ev.NormalSet, ev.AdditionSet, ev.Kind, ev.Volume, startFrame, bank, uniformTick);
                double trigHostMs = bufStartHostMs + (startFrame * 1000.0 / sampleRate);
                Volatile.Write(ref _lastTriggerHostTicks, (long)(trigHostMs * Stopwatch.Frequency / 1000.0));
                triggeredCount++;
            }
        }
        else if (!sync.IsPlaying)
        {
            _wasPlaying = false;
        }

        // Mix all active voices.
        for (int v = 0; v < MaxVoices; v++)
        {
            ref var voice = ref _voices[v];
            if (!voice.Active) continue;

            float[] buf = voice.Buffer;
            int totalFrames = buf.Length / 2;
            float gain = voice.Gain * masterVol;

            int dstFrame = voice.StartOffsetFrames;
            voice.StartOffsetFrames = 0;

            int srcFrame = voice.PositionFrames;
            while (dstFrame < framesToWrite && srcFrame < totalFrames)
            {
                int srcIdx = srcFrame * 2;
                int dstIdx = dstFrame * 2;
                stereoOut[dstIdx] += buf[srcIdx] * gain;
                stereoOut[dstIdx + 1] += buf[srcIdx + 1] * gain;
                dstFrame++;
                srcFrame++;
            }

            voice.PositionFrames = srcFrame;
            if (srcFrame >= totalFrames)
                voice.Active = false;
        }

        // Soft clip above 0.9f to keep dense chords crisp without hard distortion.
        int totalSamples = framesToWrite * 2;
        for (int i = 0; i < totalSamples; i++)
        {
            float s = stereoOut[i];
            if (s > 0.9f)
                stereoOut[i] = 0.9f + 0.1f * MathF.Tanh((s - 0.9f) * 10.0f);
            else if (s < -0.9f)
                stereoOut[i] = -0.9f + 0.1f * MathF.Tanh((s + 0.9f) * 10.0f);
        }
    }

    private static bool ShouldPlayKind(
        HitEventKind kind,
        bool playRepeats,
        bool playTails,
        bool playTicks,
        bool playLnReleases) => kind switch
    {
        HitEventKind.Note or HitEventKind.SliderHead => true,
        HitEventKind.SliderRepeat => playRepeats,
        HitEventKind.SliderTail => playTails,
        HitEventKind.SliderTick => playTicks,
        HitEventKind.ManiaLnEnd => playLnReleases,
        _ => true
    };

    private void SpawnEventSamples(
        HitSoundMask mask,
        SampleSet normalSet,
        SampleSet additionSet,
        HitEventKind kind,
        float volume,
        int startFrame,
        SoundBank bank,
        bool uniformTick)
    {
        if (volume <= 0.001f) return;

        var nSamples = bank.GetSet(normalSet);
        var aSamples = bank.GetSet(additionSet);

        if (kind == HitEventKind.SliderTick)
        {
            SpawnVoice(nSamples.SliderTick, volume, startFrame);
            return;
        }

        if (kind == HitEventKind.ManiaLnEnd)
        {
            SpawnVoice(bank.LnEnd, volume, startFrame);
            return;
        }

        if (uniformTick)
        {
            SpawnVoice(bank.NormalSet.HitNormal, volume, startFrame);
            return;
        }

        if (mask == HitSoundMask.None || (mask & HitSoundMask.Normal) != 0)
            SpawnVoice(nSamples.HitNormal, volume, startFrame);
        if ((mask & HitSoundMask.Whistle) != 0)
            SpawnVoice(aSamples.HitWhistle, volume * 0.85f, startFrame);
        if ((mask & HitSoundMask.Finish) != 0)
            SpawnVoice(aSamples.HitFinish, volume * 0.90f, startFrame);
        if ((mask & HitSoundMask.Clap) != 0)
            SpawnVoice(aSamples.HitClap, volume * 0.85f, startFrame);
    }

    private void SpawnVoice(float[] buffer, float gain, int startOffsetFrames)
    {
        if (buffer.Length < 2) return;

        int slot = -1;
        int oldestPos = -1;
        int oldestSlot = 0;

        for (int i = 0; i < MaxVoices; i++)
        {
            if (!_voices[i].Active)
            {
                slot = i;
                break;
            }
            if (_voices[i].PositionFrames > oldestPos)
            {
                oldestPos = _voices[i].PositionFrames;
                oldestSlot = i;
            }
        }

        if (slot < 0)
            slot = oldestSlot;

        _voices[slot] = new Voice
        {
            Buffer = buffer,
            PositionFrames = 0,
            StartOffsetFrames = startOffsetFrames,
            Gain = gain,
            Active = true
        };
    }

    private static int LowerBound(HitEvent[] events, double timeMs)
    {
        int lo = 0;
        int hi = events.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (events[mid].TimeMs < timeMs)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}

public sealed class BeatAudioEngine : IDisposable
{
    private readonly BeatMixer _mixer = new();
    private readonly Func<SyncSnapshot> _getSync;
    private readonly Func<ParsedBeatmap?> _getMap;
    private readonly Func<AppSettings> _getSettings;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _initializedEvent = new(false);

    private volatile bool _stopRequested;
    private SoundBank _soundBank;
    private volatile string _pendingKitName = "";
    private volatile string _pendingWavFolder = "";
    private ActiveSkinInfo? _pendingActiveSkin;
    private volatile bool _reloadKitRequested;

    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;
    public double BufferLatencyMs { get; private set; }
    public bool IsAudioRunning { get; private set; }
    public string? AudioError { get; private set; }
    public string LoadedSoundSummary => Volatile.Read(ref _soundBank).LoadedSummary;

    public bool IsMetronomeActive => _mixer.IsMetronomeActive;
    public double LastTriggerHostMs => _mixer.LastTriggerHostMs;
    public double LastMetronomeBeatHostMs => _mixer.LastMetronomeBeatHostMs;

    public BeatAudioEngine(
        Func<SyncSnapshot> getSync,
        Func<ParsedBeatmap?> getMap,
        Func<AppSettings> getSettings)
    {
        _getSync = getSync;
        _getMap = getMap;
        _getSettings = getSettings;

        var initial = getSettings();
        _soundBank = SoundBank.Create(48000, initial.SoundKit, initial.CustomWavFolder);

        _thread = new Thread(AudioLoop)
        {
            Name = "OsuBeatHitsound.WASAPI",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        _initializedEvent.Wait(TimeSpan.FromSeconds(2));
    }

    public void RequestSoundKitReload(string kitName, string customWavFolder, ActiveSkinInfo? activeSkin = null)
    {
        _pendingKitName = kitName;
        _pendingWavFolder = customWavFolder;
        Volatile.Write(ref _pendingActiveSkin, activeSkin);
        _reloadKitRequested = true;
    }

    public void RequestActiveSkinReload(ActiveSkinInfo skin)
    {
        var s = _getSettings();
        Volatile.Write(ref _pendingActiveSkin, skin);
        if (s.SoundKit == AppSettings.KitActiveSkin)
        {
            _pendingKitName = AppSettings.KitActiveSkin;
            _reloadKitRequested = true;
        }
    }

    public void SetMetronomeActive(bool active) => _mixer.SetMetronomeActive(active);

    public void TriggerPreview(HitSoundMask mask = HitSoundMask.Normal) => _mixer.TriggerPreview(mask);

    public static double HostNowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    private unsafe void AudioLoop()
    {
        IntPtr avrtHandle = IntPtr.Zero;
        IntPtr eventHandle = IntPtr.Zero;
        IntPtr pMixFormat = IntPtr.Zero;
        WasapiInterop.IAudioClient? audioClient = null;
        WasapiInterop.IAudioRenderClient? renderClient = null;

        try
        {
            avrtHandle = WasapiInterop.AvSetMmThreadCharacteristicsW("Pro Audio", out _);

            var enumeratorType = Type.GetTypeFromCLSID(WasapiInterop.ClsidMMDeviceEnumerator)
                ?? throw new InvalidOperationException("Failed to get MMDeviceEnumerator CLSID type.");
            var enumerator = (WasapiInterop.IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
                ?? throw new InvalidOperationException("Failed to create MMDeviceEnumerator."));

            int hr = enumerator.GetDefaultAudioEndpoint(WasapiInterop.ERender, WasapiInterop.EConsole, out var device);
            Marshal.ThrowExceptionForHR(hr);

            Guid clientIid = WasapiInterop.IidIAudioClient;
            hr = device.Activate(ref clientIid, WasapiInterop.ClsCtxAll, IntPtr.Zero, out object clientObj);
            Marshal.ThrowExceptionForHR(hr);
            audioClient = (WasapiInterop.IAudioClient)clientObj;

            hr = audioClient.GetMixFormat(out pMixFormat);
            Marshal.ThrowExceptionForHR(hr);

            var fmt = WasapiInterop.ParseMixFormat(pMixFormat);
            if (fmt.Format == WasapiInterop.SampleFormat.Unknown || fmt.SampleRate <= 0 || fmt.Channels <= 0)
                throw new NotSupportedException($"Unsupported WASAPI mix format: {fmt.Format}, {fmt.SampleRate}Hz, {fmt.Channels}ch, {fmt.BitsPerSample}bit.");

            SampleRate = fmt.SampleRate;
            Channels = fmt.Channels;

            // Rebuild initial bank at exact device sample rate if needed.
            var initSettings = _getSettings();
            if (_soundBank.SampleRate != SampleRate)
                _soundBank = SoundBank.Create(SampleRate, initSettings.SoundKit, initSettings.CustomWavFolder);

            hr = audioClient.GetDevicePeriod(out long defaultPeriod, out _);
            long bufferDuration = hr == 0 && defaultPeriod > 0 ? defaultPeriod * 2 : 200_000; // ~20 ms target

            eventHandle = WasapiInterop.CreateEventW(IntPtr.Zero, false, false, null);
            bool useEventCallback = false;

            if (eventHandle != IntPtr.Zero)
            {
                hr = audioClient.Initialize(
                    WasapiInterop.AudclntSharemodeShared,
                    WasapiInterop.AudclntStreamflagsEventcallback,
                    bufferDuration,
                    0,
                    pMixFormat,
                    IntPtr.Zero);

                if (hr >= 0)
                {
                    hr = audioClient.SetEventHandle(eventHandle);
                    if (hr >= 0)
                        useEventCallback = true;
                }
            }

            if (!useEventCallback)
            {
                hr = audioClient.Initialize(
                    WasapiInterop.AudclntSharemodeShared,
                    0,
                    bufferDuration,
                    0,
                    pMixFormat,
                    IntPtr.Zero);
                Marshal.ThrowExceptionForHR(hr);
            }

            hr = audioClient.GetBufferSize(out uint bufferFrameCount);
            Marshal.ThrowExceptionForHR(hr);

            BufferLatencyMs = (bufferFrameCount * 1000.0) / SampleRate;

            Guid renderIid = WasapiInterop.IidIAudioRenderClient;
            hr = audioClient.GetService(ref renderIid, out object renderObj);
            Marshal.ThrowExceptionForHR(hr);
            renderClient = (WasapiInterop.IAudioRenderClient)renderObj;

            // Pre-fill initial buffer with silence before starting.
            hr = renderClient.GetBuffer(bufferFrameCount, out IntPtr initData);
            if (hr >= 0 && initData != IntPtr.Zero)
            {
                int initBytes = (int)(bufferFrameCount * fmt.BlockAlign);
                new Span<byte>(initData.ToPointer(), initBytes).Clear();
                renderClient.ReleaseBuffer(bufferFrameCount, 0);
            }

            hr = audioClient.Start();
            Marshal.ThrowExceptionForHR(hr);

            IsAudioRunning = true;
            AudioError = null;
            _initializedEvent.Set();

            float[] mixBuf = new float[bufferFrameCount * 2];

            while (!_stopRequested)
            {
                if (_reloadKitRequested)
                {
                    _reloadKitRequested = false;
                    try
                    {
                        var newBank = SoundBank.Create(SampleRate, _pendingKitName, _pendingWavFolder, Volatile.Read(ref _pendingActiveSkin));
                        Volatile.Write(ref _soundBank, newBank);
                    }
                    catch
                    {
                        // Keep existing bank on load failure.
                    }
                }

                if (useEventCallback)
                    WasapiInterop.WaitForSingleObject(eventHandle, 20);
                else
                    Thread.Sleep(2);

                if (_stopRequested)
                    break;

                hr = audioClient.GetCurrentPadding(out uint paddingFrames);
                if (hr < 0)
                    continue;

                int framesAvailable = (int)bufferFrameCount - (int)paddingFrames;
                if (framesAvailable <= 0)
                    continue;

                hr = renderClient.GetBuffer((uint)framesAvailable, out IntPtr pData);
                if (hr < 0 || pData == IntPtr.Zero)
                    continue;

                double nowHostMs = HostNowMs();
                double bufStartHostMs = nowHostMs + (paddingFrames * 1000.0 / SampleRate);

                if (mixBuf.Length < framesAvailable * 2)
                    mixBuf = new float[framesAvailable * 2];

                _mixer.RenderBlock(
                    bufStartHostMs,
                    framesAvailable,
                    SampleRate,
                    mixBuf.AsSpan(0, framesAvailable * 2),
                    _getSync(),
                    _getMap(),
                    _soundBank,
                    _getSettings(),
                    out _);

                WriteToDeviceBuffer(pData, mixBuf, framesAvailable, fmt);
                renderClient.ReleaseBuffer((uint)framesAvailable, 0);
            }

            audioClient.Stop();
        }
        catch (Exception ex)
        {
            AudioError = ex.Message;
            IsAudioRunning = false;
            _initializedEvent.Set();
        }
        finally
        {
            IsAudioRunning = false;
            if (pMixFormat != IntPtr.Zero)
                Marshal.FreeCoTaskMem(pMixFormat);
            if (eventHandle != IntPtr.Zero)
                WasapiInterop.CloseHandle(eventHandle);
            if (avrtHandle != IntPtr.Zero)
                WasapiInterop.AvRevertMmThreadCharacteristics(avrtHandle);
            if (renderClient is not null)
                Marshal.ReleaseComObject(renderClient);
            if (audioClient is not null)
                Marshal.ReleaseComObject(audioClient);
        }
    }

    private static unsafe void WriteToDeviceBuffer(
        IntPtr pData,
        float[] stereoSrc,
        int frames,
        WasapiInterop.MixFormatInfo fmt)
    {
        int ch = fmt.Channels;
        if (fmt.Format == WasapiInterop.SampleFormat.IeeeFloat32)
        {
            float* dst = (float*)pData.ToPointer();
            for (int f = 0; f < frames; f++)
            {
                float l = stereoSrc[f * 2];
                float r = stereoSrc[f * 2 + 1];
                int baseIdx = f * ch;
                if (ch == 1)
                {
                    dst[baseIdx] = 0.5f * (l + r);
                }
                else
                {
                    dst[baseIdx] = l;
                    dst[baseIdx + 1] = r;
                    for (int c = 2; c < ch; c++)
                        dst[baseIdx + c] = 0f;
                }
            }
        }
        else if (fmt.Format == WasapiInterop.SampleFormat.Pcm16)
        {
            short* dst = (short*)pData.ToPointer();
            for (int f = 0; f < frames; f++)
            {
                short l = (short)Math.Clamp(stereoSrc[f * 2] * 32767.0f, -32768.0f, 32767.0f);
                short r = (short)Math.Clamp(stereoSrc[f * 2 + 1] * 32767.0f, -32768.0f, 32767.0f);
                int baseIdx = f * ch;
                if (ch == 1)
                {
                    dst[baseIdx] = (short)((l + r) / 2);
                }
                else
                {
                    dst[baseIdx] = l;
                    dst[baseIdx + 1] = r;
                    for (int c = 2; c < ch; c++)
                        dst[baseIdx + c] = 0;
                }
            }
        }
        else if (fmt.Format == WasapiInterop.SampleFormat.Pcm32)
        {
            int* dst = (int*)pData.ToPointer();
            for (int f = 0; f < frames; f++)
            {
                int l = (int)Math.Clamp(stereoSrc[f * 2] * 2147483647.0, int.MinValue, int.MaxValue);
                int r = (int)Math.Clamp(stereoSrc[f * 2 + 1] * 2147483647.0, int.MinValue, int.MaxValue);
                int baseIdx = f * ch;
                if (ch == 1)
                {
                    dst[baseIdx] = (int)(((long)l + r) / 2);
                }
                else
                {
                    dst[baseIdx] = l;
                    dst[baseIdx + 1] = r;
                    for (int c = 2; c < ch; c++)
                        dst[baseIdx + c] = 0;
                }
            }
        }
    }

    public void Dispose()
    {
        _stopRequested = true;
        _thread.Join(TimeSpan.FromSeconds(1));
        _initializedEvent.Dispose();
    }
}
