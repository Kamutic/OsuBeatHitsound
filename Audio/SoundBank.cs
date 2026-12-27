using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NLayer;
using NVorbis;
using OsuBeatHitsound.Models;

namespace OsuBeatHitsound.Audio;

public sealed class SampleSetSamples
{
    public float[] HitNormal { get; init; } = [];
    public float[] HitWhistle { get; init; } = [];
    public float[] HitFinish { get; init; } = [];
    public float[] HitClap { get; init; } = [];
    public float[] SliderTick { get; init; } = [];
}

/// <summary>
/// Holds pre-decoded interleaved stereo float32 buffers at the active device sample rate,
/// supporting all 3 osu! sample sets (normal / soft / drum), active osu!lazer skins
/// (.wav / .ogg / .mp3 + 0-byte muted files + built-in osu.Game.Resources.dll), custom folders,
/// and built-in synthesized kits.
/// </summary>
public sealed class SoundBank
{
    private static readonly string[] Extensions = [".wav", ".ogg", ".mp3"];

    public int SampleRate { get; }
    public string KitName { get; }
    public string LoadedSummary { get; }

    public SampleSetSamples NormalSet { get; }
    public SampleSetSamples SoftSet { get; }
    public SampleSetSamples DrumSet { get; }
    public float[] LnEnd { get; }
    public float[] MetronomeAccent { get; }
    public float[] MetronomeBeat { get; }

    // Convenience aliases for previews and self-tests.
    public float[] Normal => NormalSet.HitNormal;
    public float[] Whistle => NormalSet.HitWhistle;
    public float[] Finish => NormalSet.HitFinish;
    public float[] Clap => NormalSet.HitClap;
    public float[] Tick => NormalSet.SliderTick;

    private SoundBank(
        int sampleRate,
        string kitName,
        string loadedSummary,
        SampleSetSamples normalSet,
        SampleSetSamples softSet,
        SampleSetSamples drumSet,
        float[] lnEnd,
        float[] metroAccent,
        float[] metroBeat)
    {
        SampleRate = sampleRate;
        KitName = kitName;
        LoadedSummary = loadedSummary;
        NormalSet = normalSet;
        SoftSet = softSet;
        DrumSet = drumSet;
        LnEnd = lnEnd;
        MetronomeAccent = metroAccent;
        MetronomeBeat = metroBeat;
    }

    public SampleSetSamples GetSet(SampleSet set) => set switch
    {
        SampleSet.Soft => SoftSet,
        SampleSet.Drum => DrumSet,
        _ => NormalSet
    };

    public static SoundBank Create(int sampleRate, string kitName, string? customFolder = null, ActiveSkinInfo? activeSkin = null)
    {
        if (sampleRate < 8000) sampleRate = 48000;

        if (kitName == AppSettings.KitActiveSkin && activeSkin is not null)
            return CreateFromActiveSkin(sampleRate, activeSkin);

        float[] metroAccent = SynthesizeWoodblock(sampleRate, 1480.0, 2200.0, 0.032, 0.90f);
        float[] metroBeat = SynthesizeWoodblock(sampleRate, 1020.0, 1520.0, 0.028, 0.72f);

        if (kitName == AppSettings.KitCustomWav && !string.IsNullOrWhiteSpace(customFolder) && Directory.Exists(customFolder))
            return CreateFromFolder(sampleRate, customFolder, metroAccent, metroBeat);

        if (kitName == AppSettings.KitClassicSoft)
            return BuildClassicSoft(sampleRate, metroAccent, metroBeat);

        if (kitName == AppSettings.KitWoodblock)
            return BuildWoodblock(sampleRate, metroAccent, metroBeat);

        // If Active osu! Skin is selected but osu!lazer isn't latched yet, use Classic Soft temporarily.
        if (kitName == AppSettings.KitActiveSkin)
            return BuildClassicSoft(sampleRate, metroAccent, metroBeat, AppSettings.KitActiveSkin, "Waiting for osu!lazer skin...");

        return BuildAdofaiCrisp(sampleRate, metroAccent, metroBeat);
    }

    public static SoundBank CreateFromActiveSkin(int sampleRate, ActiveSkinInfo skin)
    {
        if (sampleRate < 8000) sampleRate = 48000;

        float[] metroAccent = SynthesizeWoodblock(sampleRate, 1480.0, 2200.0, 0.032, 0.90f);
        float[] metroBeat = SynthesizeWoodblock(sampleRate, 1020.0, 1520.0, 0.028, 0.72f);
        var synthFallback = BuildClassicSoft(sampleRate, metroAccent, metroBeat);

        Dictionary<string, byte[]>? resCache = null;
        string builtinPrefix = ResolveBuiltinPrefix(skin.Name);
        if (!string.IsNullOrEmpty(skin.LazerResourcesDllPath) && File.Exists(skin.LazerResourcesDllPath))
        {
            resCache = LoadEmbeddedHitsounds(skin.LazerResourcesDllPath, builtinPrefix);
        }

        int skinLoaded = 0;
        int muted = 0;
        int builtinFallback = 0;

        float[] LoadOne(string setName, string sampleName, float[] synthDefault)
        {
            string baseKey = $"{setName}-{sampleName}";
            foreach (string ext in Extensions)
            {
                string key = baseKey + ext;
                if (skin.FileMap.TryGetValue(key, out string? relPath))
                {
                    string fullPath = Path.Combine(skin.FilesRoot, relPath);
                    if (File.Exists(fullPath))
                    {
                        try
                        {
                            var fi = new FileInfo(fullPath);
                            if (fi.Length == 0)
                            {
                                muted++;
                                return [];
                            }
                            using var fs = File.OpenRead(fullPath);
                            var decoded = DecodeAudioStereoFloat(fs, sampleRate, ext);
                            skinLoaded++;
                            return decoded;
                        }
                        catch
                        {
                            // Fall through to next extension / fallback.
                        }
                    }
                }
            }

            // Built-in osu.Game.Resources.dll fallback for missing samples (and built-in Argon/Triangles/Classic skins).
            if (resCache is not null)
            {
                string resName = $"{builtinPrefix}{baseKey}.wav";
                if (resCache.TryGetValue(resName, out byte[]? wavBytes))
                {
                    try
                    {
                        using var ms = new MemoryStream(wavBytes, writable: false);
                        builtinFallback++;
                        return DecodeAudioStereoFloat(ms, sampleRate, ".wav");
                    }
                    catch
                    {
                        // Fall through to synth fallback.
                    }
                }
                // Secondary fallback: Legacy default skin.
                string legacyName = $"osu.Game.Resources.Skins.Legacy.{baseKey}.wav";
                if (resCache.TryGetValue(legacyName, out byte[]? legBytes))
                {
                    try
                    {
                        using var ms = new MemoryStream(legBytes, writable: false);
                        builtinFallback++;
                        return DecodeAudioStereoFloat(ms, sampleRate, ".wav");
                    }
                    catch
                    {
                        // Fall through to synth fallback.
                    }
                }
            }

            return synthDefault;
        }

        var normalSet = LoadSampleSet("normal", synthFallback.NormalSet, LoadOne);
        var softSet = LoadSampleSet("soft", synthFallback.SoftSet, LoadOne);
        var drumSet = LoadSampleSet("drum", synthFallback.DrumSet, LoadOne);

        float[] lnSource = softSet.HitNormal.Length >= 2 ? softSet.HitNormal : normalSet.HitNormal;
        float[] lnEnd = ScaleSamples(lnSource, 0.55f);

        string summary = $"{skin.Name} ({skinLoaded} skin, {muted} muted, {builtinFallback} default)";

        return new SoundBank(
            sampleRate,
            AppSettings.KitActiveSkin,
            summary,
            normalSet,
            softSet,
            drumSet,
            lnEnd,
            metroAccent,
            metroBeat);
    }

    private static SoundBank CreateFromFolder(int sampleRate, string folder, float[] metroAccent, float[] metroBeat)
    {
        var fallback = BuildAdofaiCrisp(sampleRate, metroAccent, metroBeat);
        int loadedCount = 0;
        int mutedCount = 0;

        float[] LoadOne(string setName, string sampleName, float[] synthDefault)
        {
            string[] prefixes = [setName, "normal", "soft", "drum"];
            foreach (string p in prefixes.Distinct(StringComparer.Ordinal))
            {
                string baseName = $"{p}-{sampleName}";
                foreach (string ext in Extensions)
                {
                    string candidate = Path.Combine(folder, baseName + ext);
                    if (!File.Exists(candidate)) continue;
                    try
                    {
                        var fi = new FileInfo(candidate);
                        if (fi.Length == 0)
                        {
                            mutedCount++;
                            return [];
                        }
                        using var fs = File.OpenRead(candidate);
                        loadedCount++;
                        return DecodeAudioStereoFloat(fs, sampleRate, ext);
                    }
                    catch
                    {
                        // Try next candidate.
                    }
                }
            }
            if (sampleName == "slidertick")
            {
                foreach (string ext in Extensions)
                {
                    string candidate = Path.Combine(folder, "slidertick" + ext);
                    if (!File.Exists(candidate)) continue;
                    try
                    {
                        var fi = new FileInfo(candidate);
                        if (fi.Length == 0)
                        {
                            mutedCount++;
                            return [];
                        }
                        using var fs = File.OpenRead(candidate);
                        loadedCount++;
                        return DecodeAudioStereoFloat(fs, sampleRate, ext);
                    }
                    catch { }
                }
            }
            return synthDefault;
        }

        var normalSet = LoadSampleSet("normal", fallback.NormalSet, LoadOne);
        var softSet = LoadSampleSet("soft", fallback.SoftSet, LoadOne);
        var drumSet = LoadSampleSet("drum", fallback.DrumSet, LoadOne);
        float[] lnEnd = ScaleSamples(softSet.HitNormal.Length >= 2 ? softSet.HitNormal : normalSet.HitNormal, 0.55f);

        string folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return new SoundBank(
            sampleRate,
            AppSettings.KitCustomWav,
            $"{folderName} ({loadedCount} files, {mutedCount} muted)",
            normalSet,
            softSet,
            drumSet,
            lnEnd,
            metroAccent,
            metroBeat);
    }

    private static SampleSetSamples LoadSampleSet(
        string setName,
        SampleSetSamples synth,
        Func<string, string, float[], float[]> loadOne) => new()
        {
            HitNormal = loadOne(setName, "hitnormal", synth.HitNormal),
            HitWhistle = loadOne(setName, "hitwhistle", synth.HitWhistle),
            HitFinish = loadOne(setName, "hitfinish", synth.HitFinish),
            HitClap = loadOne(setName, "hitclap", synth.HitClap),
            SliderTick = loadOne(setName, "slidertick", synth.SliderTick)
        };

    private static string ResolveBuiltinPrefix(string skinName)
    {
        if (skinName.Contains("Argon Pro", StringComparison.OrdinalIgnoreCase))
            return "osu.Game.Resources.Samples.Gameplay.ArgonPro.";
        if (skinName.Contains("Argon", StringComparison.OrdinalIgnoreCase))
            return "osu.Game.Resources.Samples.Gameplay.Argon.";
        if (skinName.Contains("Triangles", StringComparison.OrdinalIgnoreCase))
            return "osu.Game.Resources.Samples.Gameplay.";
        return "osu.Game.Resources.Skins.Legacy.";
    }

    private static Dictionary<string, byte[]> LoadEmbeddedHitsounds(string dllPath, string preferredPrefix)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        const string legacyPrefix = "osu.Game.Resources.Skins.Legacy.";
        try
        {
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            var mr = pe.GetMetadataReader();
            var corHeader = pe.PEHeaders.CorHeader;
            if (corHeader is null) return result;

            var resDir = corHeader.ResourcesDirectory;
            if (resDir.Size <= 0 || resDir.RelativeVirtualAddress <= 0) return result;

            var sec = pe.GetSectionData(resDir.RelativeVirtualAddress);
            foreach (var handle in mr.ManifestResources)
            {
                var res = mr.GetManifestResource(handle);
                if (!res.Implementation.IsNil) continue;

                string name = mr.GetString(res.Name);
                bool wanted = (name.StartsWith(preferredPrefix, StringComparison.Ordinal) ||
                               name.StartsWith(legacyPrefix, StringComparison.Ordinal)) &&
                              name.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) &&
                              (name.Contains("hitnormal", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("hitwhistle", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("hitfinish", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("hitclap", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("slidertick", StringComparison.OrdinalIgnoreCase));

                if (!wanted) continue;

                int offset = (int)res.Offset;
                if (offset < 0 || offset + 4 > sec.Length) continue;

                var reader = sec.GetReader(offset, sec.Length - offset);
                int length = reader.ReadInt32();
                if (length <= 0 || offset + 4 + length > sec.Length) continue;

                result[name] = reader.ReadBytes(length);
            }
        }
        catch
        {
            // Return whatever loaded.
        }
        return result;
    }

    private static SoundBank BuildAdofaiCrisp(int sr, float[] metroAccent, float[] metroBeat)
    {
        var set = new SampleSetSamples
        {
            HitNormal = SynthesizeAdofaiClick(sr, 0.032, 165.0, 1850.0, 0.90f),
            HitWhistle = SynthesizePing(sr, 2150.0, 0.045, 0.65f),
            HitFinish = SynthesizeFinish(sr, 95.0, 0.085, 0.85f),
            HitClap = SynthesizeClap(sr, 0.042, 0.72f),
            SliderTick = SynthesizeTick(sr, 2600.0, 0.016, 0.48f)
        };
        float[] lnEnd = SynthesizeTick(sr, 1750.0, 0.018, 0.42f);

        return new SoundBank(sr, AppSettings.KitAdofaiCrisp, AppSettings.KitAdofaiCrisp, set, set, set, lnEnd, metroAccent, metroBeat);
    }

    private static SoundBank BuildClassicSoft(
        int sr,
        float[] metroAccent,
        float[] metroBeat,
        string? kitNameOverride = null,
        string? summaryOverride = null)
    {
        var set = new SampleSetSamples
        {
            HitNormal = SynthesizeSoftDrum(sr, 130.0, 0.055, 0.88f),
            HitWhistle = SynthesizePing(sr, 1680.0, 0.060, 0.55f),
            HitFinish = SynthesizeFinish(sr, 78.0, 0.110, 0.82f),
            HitClap = SynthesizeClap(sr, 0.050, 0.62f),
            SliderTick = SynthesizeTick(sr, 1950.0, 0.018, 0.42f)
        };
        float[] lnEnd = SynthesizeTick(sr, 1400.0, 0.022, 0.36f);

        string name = kitNameOverride ?? AppSettings.KitClassicSoft;
        return new SoundBank(sr, name, summaryOverride ?? name, set, set, set, lnEnd, metroAccent, metroBeat);
    }

    private static SoundBank BuildWoodblock(int sr, float[] metroAccent, float[] metroBeat)
    {
        var set = new SampleSetSamples
        {
            HitNormal = SynthesizeWoodblock(sr, 980.0, 1490.0, 0.032, 0.90f),
            HitWhistle = SynthesizeWoodblock(sr, 1680.0, 2450.0, 0.032, 0.72f),
            HitFinish = SynthesizeWoodblock(sr, 610.0, 920.0, 0.048, 0.88f),
            HitClap = SynthesizeClap(sr, 0.036, 0.68f),
            SliderTick = SynthesizeWoodblock(sr, 2250.0, 3100.0, 0.018, 0.46f)
        };
        float[] lnEnd = SynthesizeWoodblock(sr, 1320.0, 1850.0, 0.020, 0.40f);

        return new SoundBank(sr, AppSettings.KitWoodblock, AppSettings.KitWoodblock, set, set, set, lnEnd, metroAccent, metroBeat);
    }

    private static float[] ScaleSamples(float[] src, float gain)
    {
        if (src.Length == 0) return [];
        var dst = new float[src.Length];
        for (int i = 0; i < src.Length; i++)
            dst[i] = src[i] * gain;
        return dst;
    }

    /// <summary>
    /// Universal audio decoder supporting WAV (PCM 8/16/24/32, IEEE float32), OGG Vorbis,
    /// and MP3 via magic-byte detection. Zero-byte streams return empty array (explicit silence).
    /// </summary>
    public static float[] DecodeAudioStereoFloat(Stream stream, int targetSampleRate, string? extensionHint = null)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] bytes = ms.ToArray();
        if (bytes.Length == 0)
            return [];

        if (bytes.Length >= 4)
        {
            if (bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F')
                return DecodeWavBytesStereoFloat(bytes, targetSampleRate);

            if (bytes[0] == 'O' && bytes[1] == 'g' && bytes[2] == 'g' && bytes[3] == 'S')
                return DecodeOggBytesStereoFloat(bytes, targetSampleRate);

            if ((bytes[0] == 'I' && bytes[1] == 'D' && bytes[2] == '3') ||
                (bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0))
                return DecodeMp3BytesStereoFloat(bytes, targetSampleRate);
        }

        string ext = (extensionHint ?? "").ToLowerInvariant();
        if (ext == ".ogg") return DecodeOggBytesStereoFloat(bytes, targetSampleRate);
        if (ext == ".mp3") return DecodeMp3BytesStereoFloat(bytes, targetSampleRate);
        return DecodeWavBytesStereoFloat(bytes, targetSampleRate);
    }

    /// <summary>
    /// Loads a WAV file (or OGG/MP3) and resamples to stereo float32 at targetSampleRate.
    /// Kept for compatibility with tests and external callers.
    /// </summary>
    public static float[] LoadWavStereoFloat(string path, int targetSampleRate)
    {
        using var fs = File.OpenRead(path);
        return DecodeAudioStereoFloat(fs, targetSampleRate, Path.GetExtension(path));
    }

    public static float[] DecodeOggBytesStereoFloat(byte[] bytes, int targetSampleRate)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = new VorbisReader(ms, closeOnDispose: false);
        int channels = reader.Channels;
        int sampleRate = reader.SampleRate;
        if (channels <= 0 || sampleRate <= 0)
            return [];

        var chunk = new float[4096 * channels];
        var stereo = new List<float>(sampleRate / 2);

        int read;
        while ((read = reader.ReadSamples(chunk, 0, chunk.Length)) > 0)
        {
            int frames = read / channels;
            for (int f = 0; f < frames; f++)
            {
                int b = f * channels;
                float l = Math.Clamp(chunk[b], -1.0f, 1.0f);
                float r = channels >= 2 ? Math.Clamp(chunk[b + 1], -1.0f, 1.0f) : l;
                stereo.Add(l);
                stereo.Add(r);
            }
        }

        return ResampleStereo(stereo.ToArray(), sampleRate, targetSampleRate);
    }

    public static float[] DecodeMp3BytesStereoFloat(byte[] bytes, int targetSampleRate)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var mpeg = new MpegFile(ms);
        int channels = mpeg.Channels;
        int sampleRate = mpeg.SampleRate;
        if (channels <= 0 || sampleRate <= 0)
            return [];

        var chunk = new float[4096 * channels];
        var stereo = new List<float>(sampleRate / 2);

        int read;
        while ((read = mpeg.ReadSamples(chunk, 0, chunk.Length)) > 0)
        {
            int frames = read / channels;
            for (int f = 0; f < frames; f++)
            {
                int b = f * channels;
                float l = Math.Clamp(chunk[b], -1.0f, 1.0f);
                float r = channels >= 2 ? Math.Clamp(chunk[b + 1], -1.0f, 1.0f) : l;
                stereo.Add(l);
                stereo.Add(r);
            }
        }

        return ResampleStereo(stereo.ToArray(), sampleRate, targetSampleRate);
    }

    public static float[] DecodeWavBytesStereoFloat(byte[] bytes, int targetSampleRate)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.Length < 44)
            return [];
        if (!span[..4].SequenceEqual("RIFF"u8) || !span.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Not a valid RIFF/WAVE file.");

        ushort audioFormat = 0;
        ushort numChannels = 0;
        int sampleRate = 0;
        ushort bitsPerSample = 0;
        int dataOffset = -1;
        int dataLength = 0;

        int pos = 12;
        while (pos + 8 <= span.Length)
        {
            ReadOnlySpan<byte> chunkId = span.Slice(pos, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 4, 4));
            int chunkDataPos = pos + 8;

            if (chunkDataPos + chunkSize > (uint)span.Length)
                chunkSize = (uint)(span.Length - chunkDataPos);

            if (chunkId.SequenceEqual("fmt "u8) && chunkSize >= 16)
            {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(chunkDataPos, 2));
                numChannels = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(chunkDataPos + 2, 2));
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(chunkDataPos + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(chunkDataPos + 14, 2));

                if (audioFormat == 0xFFFE && chunkSize >= 40)
                {
                    uint subFmt = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(chunkDataPos + 24, 4));
                    audioFormat = (ushort)subFmt;
                }
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = chunkDataPos;
                dataLength = (int)chunkSize;
            }

            pos = chunkDataPos + (int)chunkSize;
            if ((chunkSize & 1) != 0) pos++;
        }

        if (dataOffset < 0 || dataLength <= 0 || numChannels == 0 || sampleRate <= 0 || bitsPerSample == 0)
            return [];

        int bytesPerSample = bitsPerSample / 8;
        int frameBytes = bytesPerSample * numChannels;
        if (frameBytes <= 0)
            return [];

        int srcFrames = dataLength / frameBytes;
        if (srcFrames == 0)
            return [];

        var srcStereo = new float[srcFrames * 2];
        for (int f = 0; f < srcFrames; f++)
        {
            int fOff = dataOffset + f * frameBytes;
            float left = ReadWavSample(span, fOff, audioFormat, bitsPerSample);
            float right = numChannels >= 2
                ? ReadWavSample(span, fOff + bytesPerSample, audioFormat, bitsPerSample)
                : left;
            srcStereo[f * 2] = Math.Clamp(left, -1.0f, 1.0f);
            srcStereo[f * 2 + 1] = Math.Clamp(right, -1.0f, 1.0f);
        }

        return ResampleStereo(srcStereo, sampleRate, targetSampleRate);
    }

    private static float[] ResampleStereo(float[] srcStereo, int srcSampleRate, int targetSampleRate)
    {
        int srcFrames = srcStereo.Length / 2;
        if (srcFrames <= 1 || srcSampleRate == targetSampleRate || srcSampleRate <= 0 || targetSampleRate <= 0)
            return srcStereo;

        double ratio = srcSampleRate / (double)targetSampleRate;
        int dstFrames = Math.Max(1, (int)Math.Round(srcFrames / ratio));
        var dstStereo = new float[dstFrames * 2];

        for (int i = 0; i < dstFrames; i++)
        {
            double srcPos = i * ratio;
            int idx0 = (int)srcPos;
            if (idx0 >= srcFrames - 1)
            {
                dstStereo[i * 2] = srcStereo[(srcFrames - 1) * 2];
                dstStereo[i * 2 + 1] = srcStereo[(srcFrames - 1) * 2 + 1];
            }
            else
            {
                float frac = (float)(srcPos - idx0);
                int idx1 = idx0 + 1;
                dstStereo[i * 2] = srcStereo[idx0 * 2] + (srcStereo[idx1 * 2] - srcStereo[idx0 * 2]) * frac;
                dstStereo[i * 2 + 1] = srcStereo[idx0 * 2 + 1] + (srcStereo[idx1 * 2 + 1] - srcStereo[idx0 * 2 + 1]) * frac;
            }
        }

        return dstStereo;
    }

    private static float ReadWavSample(ReadOnlySpan<byte> span, int offset, ushort format, ushort bits)
    {
        if (format == 3 && bits == 32)
            return BinaryPrimitives.ReadSingleLittleEndian(span.Slice(offset, 4));

        if (format == 1)
        {
            switch (bits)
            {
                case 8: return (span[offset] - 128) / 128.0f;
                case 16: return BinaryPrimitives.ReadInt16LittleEndian(span.Slice(offset, 2)) / 32768.0f;
                case 24:
                {
                    int val = span[offset] | (span[offset + 1] << 8) | (span[offset + 2] << 16);
                    if ((val & 0x800000) != 0) val |= unchecked((int)0xFF000000);
                    return val / 8388608.0f;
                }
                case 32: return BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4)) / 2147483648.0f;
            }
        }

        throw new NotSupportedException($"Unsupported WAV format={format}, bits={bits}.");
    }

    private static float[] SynthesizeAdofaiClick(int sr, double durationSec, double bodyFreq, double clickFreq, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        double rngState = 0.314159265;
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double fadeOut = i > frames - 24 ? (frames - i) / 24.0 : 1.0;
            double body = Math.Sin(2.0 * Math.PI * (bodyFreq * Math.Exp(-t * 28.0) + 58.0) * t) * Math.Exp(-t * 115.0);
            double transient = Math.Sin(2.0 * Math.PI * clickFreq * t) * Math.Exp(-t * 460.0);
            rngState = NextWhite(ref rngState);
            double snap = rngState * Math.Exp(-t * 820.0) * 0.48;
            float s = Math.Clamp((float)((body * 0.62 + transient * 0.50 + snap) * gain * fadeOut), -1.0f, 1.0f);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static float[] SynthesizeSoftDrum(int sr, double bodyFreq, double durationSec, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        double rngState = 0.271828182;
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double pitch = bodyFreq * Math.Exp(-t * 18.0) + 52.0;
            double body = Math.Sin(2.0 * Math.PI * pitch * t) * Math.Exp(-t * 58.0);
            double harmonic = Math.Sin(4.0 * Math.PI * pitch * t) * Math.Exp(-t * 130.0) * 0.22;
            rngState = NextWhite(ref rngState);
            double brush = rngState * Math.Exp(-t * 360.0) * 0.18;
            float s = (float)((body * 0.85 + harmonic + brush) * gain);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static float[] SynthesizeWoodblock(int sr, double f1, double f2, double durationSec, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double attack = Math.Min(1.0, i / 12.0);
            double w1 = Math.Sin(2.0 * Math.PI * f1 * t) * Math.Exp(-t * 135.0);
            double w2 = Math.Sin(2.0 * Math.PI * f2 * t) * Math.Exp(-t * 240.0) * 0.55;
            float s = (float)((w1 + w2) * 0.65 * attack * gain);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static float[] SynthesizePing(int sr, double freq, double durationSec, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double attack = Math.Min(1.0, i / 16.0);
            double s1 = Math.Sin(2.0 * Math.PI * freq * t) * Math.Exp(-t * 82.0);
            double s2 = Math.Sin(2.0 * Math.PI * (freq * 1.498) * t) * Math.Exp(-t * 140.0) * 0.35;
            float s = (float)((s1 + s2) * 0.65 * attack * gain);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static float[] SynthesizeFinish(int sr, double freq, double durationSec, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        double rngState = 0.577215664;
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double p = freq * Math.Exp(-t * 14.0) + 42.0;
            double body = Math.Sin(2.0 * Math.PI * p * t) * Math.Exp(-t * 36.0);
            rngState = NextWhite(ref rngState);
            double splash = rngState * Math.Exp(-t * 110.0) * 0.25;
            float s = (float)((body * 0.80 + splash) * gain);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static float[] SynthesizeClap(int sr, double durationSec, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        double rngState = 0.161803398;
        double hpPrev = 0.0;
        double lpPrev = 0.0;
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double raw = NextWhite(ref rngState);
            double lp = lpPrev + 0.35 * (raw - lpPrev);
            double bp = lp - hpPrev;
            hpPrev = hpPrev + 0.08 * (lp - hpPrev);
            lpPrev = lp;
            double burst1 = Math.Exp(-t * 210.0);
            double burst2 = t > 0.006 ? Math.Exp(-(t - 0.006) * 140.0) * 0.75 : 0.0;
            float s = Math.Clamp((float)(bp * (burst1 + burst2) * 1.45 * gain), -1.0f, 1.0f);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static float[] SynthesizeTick(int sr, double freq, double durationSec, float gain)
    {
        int frames = Math.Max(16, (int)(sr * durationSec));
        var data = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sr;
            double attack = Math.Min(1.0, i / 8.0);
            double sig = Math.Sin(2.0 * Math.PI * freq * t) * Math.Exp(-t * 290.0);
            float s = (float)(sig * attack * gain);
            data[i * 2] = s;
            data[i * 2 + 1] = s;
        }
        RemoveDcAndFade(data);
        return data;
    }

    private static double NextWhite(ref double state)
    {
        uint x = unchecked((uint)(state * 4294967295.0));
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        state = x / 4294967295.0;
        return state * 2.0 - 1.0;
    }

    private static void RemoveDcAndFade(float[] stereo)
    {
        int frames = stereo.Length / 2;
        if (frames == 0) return;

        double sumL = 0.0, sumR = 0.0;
        for (int i = 0; i < frames; i++)
        {
            sumL += stereo[i * 2];
            sumR += stereo[i * 2 + 1];
        }
        float dcL = (float)(sumL / frames);
        float dcR = (float)(sumR / frames);

        int fadeFrames = Math.Min(32, frames / 4);
        for (int i = 0; i < frames; i++)
        {
            float fade = i >= frames - fadeFrames ? (frames - i) / (float)fadeFrames : 1.0f;
            stereo[i * 2] = (stereo[i * 2] - dcL) * fade;
            stereo[i * 2 + 1] = (stereo[i * 2 + 1] - dcR) * fade;
        }
    }
}
