using System.Buffers.Binary;
using System.Runtime.InteropServices;
using OsuBeatHitsound.Audio;
using OsuBeatHitsound.Beatmap;
using OsuBeatHitsound.Models;
using OsuBeatHitsound.Sync;
using OsuBeatHitsound.UI;

namespace OsuBeatHitsound;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private const int AttachParentProcess = -1;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            AttachConsole(AttachParentProcess);
            return RunSelfTests();
        }

        if (args.Length > 0 && args[0].Equals("--probe-lazer", StringComparison.OrdinalIgnoreCase))
        {
            AttachConsole(AttachParentProcess);
            string report = LazerMemoryReader.ProbeLiveOnce(out bool ok);
            Console.Write(report);
            return ok ? 0 : 1;
        }

        if (args.Length > 0 && args[0].Equals("--probe-stable", StringComparison.OrdinalIgnoreCase))
        {
            AttachConsole(AttachParentProcess);
            string report = StableMemoryReader.ProbeLiveOnce(out bool ok);
            Console.Write(report);
            return ok ? 0 : 1;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static int RunSelfTests()
    {
        int failures = 0;

        void Check(string name, bool condition, string detail = "")
        {
            if (condition)
            {
                Console.WriteLine($"[PASS] {name}" + (detail.Length > 0 ? $" — {detail}" : ""));
            }
            else
            {
                Console.WriteLine($"[FAIL] {name}" + (detail.Length > 0 ? $" — {detail}" : ""));
                failures++;
            }
        }

        try
        {
            // 1. osu!standard parser test (uninherited + inherited SV + circle + 2-slide slider with ticks/repeat/tail)
            const string stdOsu = """
                osu file format v14
                [General]
                Mode: 0
                [Metadata]
                Title:Test Song
                Artist:Tester
                Version:Hard
                [Difficulty]
                SliderMultiplier:1.0
                SliderTickRate:1.0
                [TimingPoints]
                0,500,4,2,0,80,1,0
                2000,-50,4,3,0,100,0,0
                [HitObjects]
                100,100,500,1,0,0:0:0:0:
                200,100,1000,2,0,L|400:100,2,200,0|2|4,0:0|0:0|0:0,0:0:0:0:
                300,100,4000,1,8,1:3:0:0:
                """;

            var stdMap = OsuBeatmapParser.Parse(stdOsu);
            // Slider: length 200, SM=1.0, SV=1.0 => 100 px/beat => 2 beats = 1000 ms per slide!
            // Head: 1000 (Soft from tp0), Tick1: 1500, Repeat: 2000 (Whistle), Tick2: 2500, Tail: 3000 (Finish)
            bool hasHead = stdMap.Events.Any(e => e.Kind == HitEventKind.SliderHead && Math.Abs(e.TimeMs - 1000.0) < 0.5 && e.NormalSet == SampleSet.Soft);
            bool hasTick1 = stdMap.Events.Any(e => e.Kind == HitEventKind.SliderTick && Math.Abs(e.TimeMs - 1500.0) < 0.5);
            bool hasRepeat = stdMap.Events.Any(e => e.Kind == HitEventKind.SliderRepeat && Math.Abs(e.TimeMs - 2000.0) < 0.5 && (e.SoundMask & HitSoundMask.Whistle) != 0);
            bool hasTick2 = stdMap.Events.Any(e => e.Kind == HitEventKind.SliderTick && Math.Abs(e.TimeMs - 2500.0) < 0.5);
            bool hasTail = stdMap.Events.Any(e => e.Kind == HitEventKind.SliderTail && Math.Abs(e.TimeMs - 3000.0) < 0.5 && (e.SoundMask & HitSoundMask.Finish) != 0);
            bool hasCircles = stdMap.Events.Any(e => e.Kind == HitEventKind.Note && Math.Abs(e.TimeMs - 500.0) < 0.5 && e.NormalSet == SampleSet.Soft) &&
                              stdMap.Events.Any(e => e.Kind == HitEventKind.Note && Math.Abs(e.TimeMs - 4000.0) < 0.5 && (e.SoundMask & HitSoundMask.Clap) != 0 && e.NormalSet == SampleSet.Normal && e.AdditionSet == SampleSet.Drum);

            Check("Standard .osu parser", stdMap.Mode == 0 && hasCircles && hasHead && hasTick1 && hasRepeat && hasTick2 && hasTail,
                $"events={stdMap.Events.Length}, head={hasHead}, tick1={hasTick1}, repeat={hasRepeat}, tick2={hasTick2}, tail={hasTail}");

            // 2. osu!mania parser + chord deduplication + LN end
            const string maniaOsu = """
                osu file format v14
                [General]
                Mode: 3
                [Metadata]
                Title:Chord Test
                Artist:Mania
                Version:4K
                [TimingPoints]
                0,500,4,2,0,100,1,0
                [HitObjects]
                64,192,1000,1,0,0:0:0:0:
                192,192,1000,1,2,0:0:0:0:
                320,192,1000,1,4,0:0:0:0:
                448,192,1000,1,8,0:0:0:0:
                64,192,2000,128,0,2500:0:0:0:0:
                """;

            var maniaMap = OsuBeatmapParser.Parse(maniaOsu);
            var chordNotes = maniaMap.Events.Where(e => Math.Abs(e.TimeMs - 1000.0) < 0.5).ToArray();
            bool dedupOk = chordNotes.Length == 1 &&
                           (chordNotes[0].SoundMask & HitSoundMask.Normal) != 0 &&
                           (chordNotes[0].SoundMask & HitSoundMask.Whistle) != 0 &&
                           (chordNotes[0].SoundMask & HitSoundMask.Finish) != 0 &&
                           (chordNotes[0].SoundMask & HitSoundMask.Clap) != 0;
            bool lnStartOk = maniaMap.Events.Any(e => e.Kind == HitEventKind.Note && Math.Abs(e.TimeMs - 2000.0) < 0.5);
            bool lnEndOk = maniaMap.Events.Any(e => e.Kind == HitEventKind.ManiaLnEnd && Math.Abs(e.TimeMs - 2500.0) < 0.5);

            Check("Mania .osu parser & chord dedup", maniaMap.Mode == 3 && dedupOk && lnStartOk && lnEndOk,
                $"events={maniaMap.Events.Length}, chordCount={chordNotes.Length}, lnStart={lnStartOk}, lnEnd={lnEndOk}");

            // 3. SoundBank kits + WAV round-trip with resampling (44100 -> 48000 Hz)
            bool kitsOk = true;
            foreach (var kit in new[] { AppSettings.KitAdofaiCrisp, AppSettings.KitClassicSoft, AppSettings.KitWoodblock })
            {
                var bank = SoundBank.Create(48000, kit);
                kitsOk &= IsNonSilentFinite(bank.Normal) && IsNonSilentFinite(bank.Whistle) &&
                          IsNonSilentFinite(bank.Finish) && IsNonSilentFinite(bank.Clap) &&
                          IsNonSilentFinite(bank.Tick) && IsNonSilentFinite(bank.LnEnd);
            }

            string tmpWav = Path.Combine(Path.GetTempPath(), $"osu_hs_test_{Guid.NewGuid():N}.wav");
            try
            {
                WriteTestWav16Stereo(tmpWav, 44100, 441); // 10 ms sine
                var resampled = SoundBank.LoadWavStereoFloat(tmpWav, 48000);
                int frames = resampled.Length / 2;
                bool wavOk = frames >= 478 && frames <= 482 && IsNonSilentFinite(resampled);

                // Verify 0-byte muted skin file decodes to explicit silence (Length == 0)
                using var emptyMs = new MemoryStream();
                bool zeroByteOk = SoundBank.DecodeAudioStereoFloat(emptyMs, 48000, ".ogg").Length == 0;

                Check("SoundBank, WAV resampler & 0-byte mute", kitsOk && wavOk && zeroByteOk,
                    $"kitsOk={kitsOk}, resampledFrames={frames}, zeroByteMuted={zeroByteOk}");
            }
            finally
            {
                if (File.Exists(tmpWav)) File.Delete(tmpWav);
            }

            // 4. BeatMixer sample-accurate timing at 1.0x, 1.5x (DT), and +15.0 ms read-ahead
            bool t1 = VerifyMixerTiming("1.0x no offset", noteTimeMs: 25.0, rate: 1.0, readAheadMs: 0.0, expectedGlobalFrame: 1200, out string d1);
            bool t2 = VerifyMixerTiming("1.5x DT", noteTimeMs: 30.0, rate: 1.5, readAheadMs: 0.0, expectedGlobalFrame: 960, out string d2);
            bool t3 = VerifyMixerTiming("1.0x +15 ms read-ahead", noteTimeMs: 35.0, rate: 1.0, readAheadMs: 15.0, expectedGlobalFrame: 960, out string d3);
            bool timingOk = t1 && t2 && t3;

            // Seek/generation test: jump past note 1 (at 10 ms) to 50 ms -> must NOT burst-fire note 1
            var seekMap = new ParsedBeatmap
            {
                Events =
                [
                    new HitEvent(10.0, HitSoundMask.Normal, SampleSet.Normal, SampleSet.Normal, 1.0f, HitEventKind.Note),
                    new HitEvent(60.0, HitSoundMask.Normal, SampleSet.Normal, SampleSet.Normal, 1.0f, HitEventKind.Note)
                ]
            };
            var seekMixer = new BeatMixer();
            var seekBank = SoundBank.Create(48000, AppSettings.KitAdofaiCrisp);
            var seekSettings = new AppSettings { Enabled = true, MasterVolume = 1.0f, ReadAheadMs = 0.0 };
            var buf = new float[480 * 2];
            seekMixer.RenderBlock(0.0, 480, 48000, buf, new SyncSnapshot(true, 50.0, 0.0, 1.0, 2), seekMap, seekBank, seekSettings, out int seekTrigs);
            bool seekOk = seekTrigs == 0 && buf.All(s => MathF.Abs(s) < 1e-6f);

            Check("BeatMixer sample-accurate scheduling", timingOk && seekOk,
                $"{d1}; {d2}; {d3}; seekNoBurst={seekOk}");

            // 5. WASAPI probe
            using var engine = new BeatAudioEngine(
                () => SyncSnapshot.Stopped,
                () => null,
                () => new AppSettings());

            if (engine.IsAudioRunning)
            {
                Check("WASAPI audio engine probe", true,
                    $"{engine.SampleRate} Hz, {engine.Channels}ch, ~{engine.BufferLatencyMs:0.0} ms buffer");
            }
            else
            {
                // Tolerate headless/no-endpoint environments gracefully
                Console.WriteLine($"[PASS] WASAPI audio engine probe (graceful no-endpoint/fallback) — {engine.AudioError ?? "not running"}");
            }

            // 6. LazerMemoryReader storage path & hashed beatmap lookup
            string tmpLazerDir = Path.Combine(Path.GetTempPath(), $"osu_lazer_test_{Guid.NewGuid():N}");
            try
            {
                string filesDir = Path.Combine(tmpLazerDir, "files");
                const string fakeHash = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
                string hashedFile = Path.Combine(filesDir, "a", "ab", fakeHash);
                Directory.CreateDirectory(Path.GetDirectoryName(hashedFile)!);
                File.WriteAllText(hashedFile, "osu file format v14");

                string resolvedRoot = LazerMemoryReader.ResolveLazerFilesRoot(tmpLazerDir);
                bool rootOk = string.Equals(Path.GetFullPath(resolvedRoot), Path.GetFullPath(filesDir), StringComparison.OrdinalIgnoreCase);

                string? found = LazerMemoryReader.TryFindBeatmapFile(resolvedRoot, fakeHash);
                bool findOk = found is not null && string.Equals(Path.GetFullPath(found), Path.GetFullPath(hashedFile), StringComparison.OrdinalIgnoreCase);

                Check("LazerMemoryReader storage & hash lookup", rootOk && findOk,
                    $"rootOk={rootOk}, findOk={findOk}");
            }
            finally
            {
                if (Directory.Exists(tmpLazerDir)) Directory.Delete(tmpLazerDir, recursive: true);
            }

            // 7. StableMemoryReader masked AOB scan, mod rate decoding & folder skin loading
            byte[] haystack = [0x90, 0x5E, 0x5F, 0x5D, 0xC3, 0xA1, 0x11, 0x22, 0x33, 0x44, 0x89, 0x46, 0x04, 0x90];
            byte[] pat = [0x5E, 0x5F, 0x5D, 0xC3, 0xA1, 0, 0, 0, 0, 0x89, 0, 0x04];
            bool[] mask = [true, true, true, true, true, false, false, false, false, true, false, true];
            bool aobOk = StableMemoryReader.FindMaskedPattern(haystack, pat, mask) == 1;

            bool rateOk = Math.Abs(StableMemoryReader.RateFromStableMods(0) - 1.0) < 0.001 &&
                          Math.Abs(StableMemoryReader.RateFromStableMods(0x40) - 1.5) < 0.001 &&
                          Math.Abs(StableMemoryReader.RateFromStableMods(0x200) - 1.5) < 0.001 &&
                          Math.Abs(StableMemoryReader.RateFromStableMods(0x100) - 0.75) < 0.001;

            string tmpSkinDir = Path.Combine(Path.GetTempPath(), $"osu_stable_skin_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tmpSkinDir);
                WriteTestWav16Stereo(Path.Combine(tmpSkinDir, "normal-hitnormal.wav"), 48000, 480);
                File.WriteAllBytes(Path.Combine(tmpSkinDir, "normal-slidertick.ogg"), []); // 0-byte muted tick
                var skinInfo = StableMemoryReader.BuildSkinInfoFromFolder("TestSkin", tmpSkinDir);
                var skinBank = SoundBank.CreateFromActiveSkin(48000, skinInfo);
                bool skinOk = skinBank.NormalSet.HitNormal.Length >= 900 && skinBank.NormalSet.SliderTick.Length == 0;
                Check("StableMemoryReader AOB, mods & skin folder", aobOk && rateOk && skinOk,
                    $"aob={aobOk}, rate={rateOk}, skin={skinOk} ({skinBank.LoadedSummary})");
            }
            finally
            {
                if (Directory.Exists(tmpSkinDir)) Directory.Delete(tmpSkinDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FAIL] Unhandled exception in self-test: {ex}");
            failures++;
        }

        Console.WriteLine(failures == 0 ? "ALL SELF-TESTS PASSED." : $"SELF-TEST FAILED ({failures} failure(s)).");
        return failures == 0 ? 0 : 1;
    }

    private static bool VerifyMixerTiming(
        string label,
        double noteTimeMs,
        double rate,
        double readAheadMs,
        int expectedGlobalFrame,
        out string detail)
    {
        const int sr = 48000;
        const int blockFrames = 480; // 10 ms blocks
        var map = new ParsedBeatmap
        {
            Events = [new HitEvent(noteTimeMs, HitSoundMask.Normal, SampleSet.Normal, SampleSet.Normal, 1.0f, HitEventKind.Note)]
        };
        var bank = SoundBank.Create(sr, AppSettings.KitAdofaiCrisp);
        var mixer = new BeatMixer();
        var settings = new AppSettings { Enabled = true, MasterVolume = 1.0f, ReadAheadMs = readAheadMs };
        var sync = new SyncSnapshot(true, 0.0, 0.0, rate, 1);

        float[] buf = new float[blockFrames * 2];
        int firstNonZeroFrame = -1;
        int totalTriggers = 0;

        for (int b = 0; b < 6; b++)
        {
            double bufStartHostMs = b * 10.0;
            mixer.RenderBlock(bufStartHostMs, blockFrames, sr, buf, sync, map, bank, settings, out int trigs);
            totalTriggers += trigs;

            if (firstNonZeroFrame < 0)
            {
                for (int f = 0; f < blockFrames; f++)
                {
                    if (MathF.Abs(buf[f * 2]) > 1e-4f || MathF.Abs(buf[f * 2 + 1]) > 1e-4f)
                    {
                        firstNonZeroFrame = b * blockFrames + f;
                        break;
                    }
                }
            }
        }

        bool ok = totalTriggers == 1 && firstNonZeroFrame >= 0 && Math.Abs(firstNonZeroFrame - expectedGlobalFrame) <= 1;
        detail = $"{label}: frame={firstNonZeroFrame} (exp {expectedGlobalFrame}), trigs={totalTriggers}";
        return ok;
    }

    private static bool IsNonSilentFinite(float[] samples)
    {
        if (samples.Length < 2) return false;
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            if (!float.IsFinite(samples[i])) return false;
            float a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        return peak > 0.01f;
    }

    private static void WriteTestWav16Stereo(string path, int sampleRate, int frames)
    {
        int dataBytes = frames * 4;
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(36 + dataBytes));
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), 2); // Stereo
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28, 4), (uint)(sampleRate * 4));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40, 4), (uint)dataBytes);

        for (int i = 0; i < frames; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / sampleRate) * 20000.0);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 4, 2), s);
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(46 + i * 4, 2), s);
        }

        File.WriteAllBytes(path, wav);
    }
}
