using System.Globalization;
using OsuBeatHitsound.Models;

namespace OsuBeatHitsound.Beatmap;

public static class OsuBeatmapParser
{
    private const double ChordMergeWindowMs = 2.0;

    private readonly record struct RawTimingPoint(
        double Time,
        double BeatLength,
        bool Uninherited,
        SampleSet SampleSet,
        int Volume,
        int Order);

    private readonly record struct RawHitObject(
        double Time,
        int Type,
        int HitSound,
        string[] Parts,
        int Order);

    public static ParsedBeatmap Parse(string osuContent)
    {
        string title = "";
        string artist = "";
        string version = "";
        int mode = 0;
        double sliderMultiplier = 1.4;
        double sliderTickRate = 1.0;

        var timingPoints = new List<RawTimingPoint>(64);
        var hitObjects = new List<RawHitObject>(512);

        string section = "";
        int tpOrder = 0;
        int hoOrder = 0;

        using var reader = new StringReader(osuContent);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line;
                continue;
            }

            switch (section)
            {
                case "[General]":
                    if (TryParseKeyValue(line, out string gk, out string gv) &&
                        gk.Equals("Mode", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(gv, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMode))
                    {
                        mode = parsedMode;
                    }
                    break;

                case "[Metadata]":
                    if (TryParseKeyValue(line, out string mk, out string mv))
                    {
                        if (mk.Equals("Title", StringComparison.OrdinalIgnoreCase))
                            title = mv;
                        else if (mk.Equals("Artist", StringComparison.OrdinalIgnoreCase))
                            artist = mv;
                        else if (mk.Equals("Version", StringComparison.OrdinalIgnoreCase))
                            version = mv;
                    }
                    break;

                case "[Difficulty]":
                    if (TryParseKeyValue(line, out string dk, out string dv))
                    {
                        if (dk.Equals("SliderMultiplier", StringComparison.OrdinalIgnoreCase) &&
                            TryParseDouble(dv, out double sm) && sm > 0.01)
                        {
                            sliderMultiplier = sm;
                        }
                        else if (dk.Equals("SliderTickRate", StringComparison.OrdinalIgnoreCase) &&
                                 TryParseDouble(dv, out double str) && str > 0.01)
                        {
                            sliderTickRate = str;
                        }
                    }
                    break;

                case "[TimingPoints]":
                    if (TryParseTimingPoint(line, tpOrder++, out var tp))
                        timingPoints.Add(tp);
                    break;

                case "[HitObjects]":
                    if (TryParseHitObject(line, hoOrder++, out var ho))
                        hitObjects.Add(ho);
                    break;
            }
        }

        // Stable sort timing points and hit objects by timestamp.
        timingPoints.Sort(static (a, b) =>
        {
            int cmp = a.Time.CompareTo(b.Time);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        hitObjects.Sort(static (a, b) =>
        {
            int cmp = a.Time.CompareTo(b.Time);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        double baseBeatLength = 500.0; // Default 120 BPM fallback
        double svMultiplier = 1.0;
        SampleSet tpSampleSet = SampleSet.Normal;
        int tpVolume = 100;
        int tpIndex = 0;

        // Seed initial timing point if there is one (match osu! behavior for objects before first uninherited).
        for (int i = 0; i < timingPoints.Count; i++)
        {
            if (timingPoints[i].Uninherited)
            {
                baseBeatLength = timingPoints[i].BeatLength;
                tpSampleSet = timingPoints[i].SampleSet != SampleSet.Default ? timingPoints[i].SampleSet : SampleSet.Normal;
                tpVolume = timingPoints[i].Volume;
                break;
            }
        }

        var rawEvents = new List<HitEvent>(hitObjects.Count * 2);

        foreach (var ho in hitObjects)
        {
            while (tpIndex < timingPoints.Count && timingPoints[tpIndex].Time <= ho.Time + 0.01)
            {
                var tp = timingPoints[tpIndex++];
                if (tp.Uninherited)
                {
                    if (tp.BeatLength > 0.0 && double.IsFinite(tp.BeatLength))
                        baseBeatLength = tp.BeatLength;
                    svMultiplier = 1.0;
                }
                else
                {
                    if (tp.BeatLength < 0.0 && double.IsFinite(tp.BeatLength))
                        svMultiplier = Math.Clamp(-100.0 / tp.BeatLength, 0.1, 10.0);
                }

                if (tp.SampleSet != SampleSet.Default)
                    tpSampleSet = tp.SampleSet;

                if (tp.Volume >= 0)
                    tpVolume = Math.Clamp(tp.Volume, 0, 100);
            }

            float baseVol = Math.Clamp(tpVolume / 100f, 0.0f, 1.0f);
            bool isCircle = (ho.Type & 1) != 0;
            bool isSlider = (ho.Type & 2) != 0;
            bool isSpinner = (ho.Type & 8) != 0;
            bool isManiaHold = (ho.Type & 128) != 0;

            if (isManiaHold)
            {
                int colonIdx = ho.Parts.Length > 5 ? ho.Parts[5].IndexOf(':') : -1;
                string endTimeStr = ho.Parts.Length > 5
                    ? (colonIdx >= 0 ? ho.Parts[5][..colonIdx] : ho.Parts[5])
                    : "";
                string hitSampleStr = colonIdx >= 0 ? ho.Parts[5][(colonIdx + 1)..] : "";

                ResolveHitSample(hitSampleStr, tpSampleSet, baseVol, out var normalSet, out var addSet, out float vol);
                var mask = ToSoundMask(ho.HitSound);
                rawEvents.Add(new HitEvent(ho.Time, mask, normalSet, addSet, vol, HitEventKind.Note));

                if (TryParseDouble(endTimeStr, out double endTime) && endTime > ho.Time)
                {
                    rawEvents.Add(new HitEvent(endTime, HitSoundMask.Normal, SampleSet.Soft, SampleSet.Soft, vol * 0.7f, HitEventKind.ManiaLnEnd));
                }
            }
            else if (isSlider)
            {
                int slides = 1;
                if (ho.Parts.Length > 6 && int.TryParse(ho.Parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s > 0)
                    slides = s;

                double length = 0.0;
                if (ho.Parts.Length > 7 && TryParseDouble(ho.Parts[7], out double len) && len > 0.0)
                    length = len;

                int[]? edgeSounds = null;
                if (ho.Parts.Length > 8 && ho.Parts[8].Length > 0)
                {
                    var esParts = ho.Parts[8].Split('|');
                    edgeSounds = new int[esParts.Length];
                    for (int e = 0; e < esParts.Length; e++)
                    {
                        if (int.TryParse(esParts[e], NumberStyles.Integer, CultureInfo.InvariantCulture, out int esVal))
                            edgeSounds[e] = esVal;
                    }
                }

                (SampleSet Normal, SampleSet Addition)[]? edgeSets = null;
                if (ho.Parts.Length > 9 && ho.Parts[9].Length > 0)
                {
                    var setParts = ho.Parts[9].Split('|');
                    edgeSets = new (SampleSet, SampleSet)[setParts.Length];
                    for (int e = 0; e < setParts.Length; e++)
                    {
                        var pair = setParts[e].Split(':');
                        var nSet = pair.Length >= 1 ? ParseSampleSet(pair[0]) : SampleSet.Default;
                        var aSet = pair.Length >= 2 ? ParseSampleSet(pair[1]) : SampleSet.Default;
                        edgeSets[e] = (nSet, aSet);
                    }
                }

                string hitSampleStr = ho.Parts.Length > 10 ? ho.Parts[10] : "";
                ResolveHitSample(hitSampleStr, tpSampleSet, baseVol, out var defNormalSet, out var defAddSet, out float vol);

                void ResolveEdgeSet(int edgeIdx, out SampleSet edgeNorm, out SampleSet edgeAdd)
                {
                    if (edgeSets is not null && edgeIdx < edgeSets.Length)
                    {
                        edgeNorm = edgeSets[edgeIdx].Normal != SampleSet.Default ? edgeSets[edgeIdx].Normal : defNormalSet;
                        edgeAdd = edgeSets[edgeIdx].Addition != SampleSet.Default ? edgeSets[edgeIdx].Addition : edgeNorm;
                    }
                    else
                    {
                        edgeNorm = defNormalSet;
                        edgeAdd = defAddSet;
                    }
                }

                double pxPerBeat = sliderMultiplier * 100.0 * svMultiplier;
                double slideDuration = (length > 0.0 && pxPerBeat > 0.0 && baseBeatLength > 0.0)
                    ? (length / pxPerBeat) * baseBeatLength
                    : 0.0;

                if (!double.IsFinite(slideDuration) || slideDuration <= 0.0)
                {
                    var headMask = edgeSounds is { Length: > 0 } ? ToSoundMask(edgeSounds[0]) : ToSoundMask(ho.HitSound);
                    ResolveEdgeSet(0, out var hNorm, out var hAdd);
                    rawEvents.Add(new HitEvent(ho.Time, headMask, hNorm, hAdd, vol, HitEventKind.SliderHead));
                    continue;
                }

                // Slider head
                var headSound = edgeSounds is { Length: > 0 } ? ToSoundMask(edgeSounds[0]) : ToSoundMask(ho.HitSound);
                ResolveEdgeSet(0, out var headNorm, out var headAdd);
                rawEvents.Add(new HitEvent(ho.Time, headSound, headNorm, headAdd, vol, HitEventKind.SliderHead));

                // Ticks inside each span
                double tickInterval = baseBeatLength / sliderTickRate;
                if (double.IsFinite(tickInterval) && tickInterval > 5.0 && slideDuration > 20.0)
                {
                    for (int k = 0; k < slides; k++)
                    {
                        double spanStart = ho.Time + k * slideDuration;
                        double spanEnd = spanStart + slideDuration;
                        if (k % 2 == 0)
                        {
                            for (double d = tickInterval; d < slideDuration - 10.0; d += tickInterval)
                            {
                                double t = spanStart + d;
                                rawEvents.Add(new HitEvent(t, HitSoundMask.Normal, defNormalSet, defNormalSet, vol * 0.65f, HitEventKind.SliderTick));
                            }
                        }
                        else
                        {
                            // Reverse span: mirror tick distances so they align chronologically
                            int maxTick = (int)Math.Floor((slideDuration - 10.0) / tickInterval);
                            for (int ti = maxTick; ti >= 1; ti--)
                            {
                                double t = spanEnd - ti * tickInterval;
                                if (t > spanStart + 10.0 && t < spanEnd - 10.0)
                                    rawEvents.Add(new HitEvent(t, HitSoundMask.Normal, defNormalSet, defNormalSet, vol * 0.65f, HitEventKind.SliderTick));
                            }
                        }
                    }
                }

                // Repeats (edges 1 .. slides - 1)
                for (int k = 1; k < slides; k++)
                {
                    double repeatTime = ho.Time + k * slideDuration;
                    var repeatMask = (edgeSounds is not null && k < edgeSounds.Length)
                        ? ToSoundMask(edgeSounds[k])
                        : ToSoundMask(ho.HitSound);
                    ResolveEdgeSet(k, out var rNorm, out var rAdd);
                    rawEvents.Add(new HitEvent(repeatTime, repeatMask, rNorm, rAdd, vol, HitEventKind.SliderRepeat));
                }

                // Tail (edge slides)
                double tailTime = ho.Time + slides * slideDuration;
                var tailMask = (edgeSounds is not null && slides < edgeSounds.Length)
                    ? ToSoundMask(edgeSounds[slides])
                    : ToSoundMask(ho.HitSound);
                ResolveEdgeSet(slides, out var tNorm, out var tAdd);
                rawEvents.Add(new HitEvent(tailTime, tailMask, tNorm, tAdd, vol * 0.85f, HitEventKind.SliderTail));
            }
            else if (isCircle)
            {
                string hitSampleStr = ho.Parts.Length > 5 ? ho.Parts[5] : "";
                ResolveHitSample(hitSampleStr, tpSampleSet, baseVol, out var normalSet, out var addSet, out float vol);
                var mask = ToSoundMask(ho.HitSound);
                rawEvents.Add(new HitEvent(ho.Time, mask, normalSet, addSet, vol, HitEventKind.Note));
            }
            else if (isSpinner)
            {
                // Standard spinners have no discrete beat hit on start.
            }
        }

        var merged = DeduplicateAndSort(rawEvents);

        return new ParsedBeatmap
        {
            Title = title,
            Artist = artist,
            Version = version,
            Mode = mode,
            SliderMultiplier = sliderMultiplier,
            SliderTickRate = sliderTickRate,
            Events = merged
        };
    }

    private static HitEvent[] DeduplicateAndSort(List<HitEvent> rawEvents)
    {
        if (rawEvents.Count == 0)
            return [];

        rawEvents.Sort(static (a, b) =>
        {
            int cmp = a.TimeMs.CompareTo(b.TimeMs);
            if (cmp != 0) return cmp;
            return GetKindPriority(a.Kind).CompareTo(GetKindPriority(b.Kind));
        });

        // Merge events of the same category within ChordMergeWindowMs (2 ms).
        var merged = new List<HitEvent>(rawEvents.Count);
        foreach (var ev in rawEvents)
        {
            int cat = GetMergeCategory(ev.Kind);
            bool combined = false;

            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var prev = merged[i];
                if (ev.TimeMs - prev.TimeMs > ChordMergeWindowMs)
                    break;

                if (GetMergeCategory(prev.Kind) == cat)
                {
                    merged[i] = new HitEvent(
                        prev.TimeMs,
                        prev.SoundMask | ev.SoundMask,
                        prev.NormalSet != SampleSet.Default ? prev.NormalSet : ev.NormalSet,
                        prev.AdditionSet != SampleSet.Default ? prev.AdditionSet : ev.AdditionSet,
                        Math.Max(prev.Volume, ev.Volume),
                        prev.Kind);
                    combined = true;
                    break;
                }
            }

            if (!combined)
                merged.Add(ev);
        }

        // Suppress ManiaLnEnd if a primary note hits within <= 2.0 ms.
        var finalList = new List<HitEvent>(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            var ev = merged[i];
            if (ev.Kind == HitEventKind.ManiaLnEnd)
            {
                bool nearPrimary = false;
                for (int j = i - 1; j >= 0 && ev.TimeMs - merged[j].TimeMs <= ChordMergeWindowMs; j--)
                {
                    if (GetMergeCategory(merged[j].Kind) == 0)
                    {
                        nearPrimary = true;
                        break;
                    }
                }
                if (!nearPrimary)
                {
                    for (int j = i + 1; j < merged.Count && merged[j].TimeMs - ev.TimeMs <= ChordMergeWindowMs; j++)
                    {
                        if (GetMergeCategory(merged[j].Kind) == 0)
                        {
                            nearPrimary = true;
                            break;
                        }
                    }
                }
                if (nearPrimary)
                    continue;
            }

            finalList.Add(ev);
        }

        return finalList.ToArray();
    }

    private static int GetMergeCategory(HitEventKind kind) => kind switch
    {
        HitEventKind.Note or HitEventKind.SliderHead => 0,
        HitEventKind.SliderRepeat => 1,
        HitEventKind.SliderTail => 2,
        HitEventKind.SliderTick => 3,
        HitEventKind.ManiaLnEnd => 4,
        _ => 0
    };

    private static int GetKindPriority(HitEventKind kind) => kind switch
    {
        HitEventKind.Note => 0,
        HitEventKind.SliderHead => 1,
        HitEventKind.SliderRepeat => 2,
        HitEventKind.SliderTail => 3,
        HitEventKind.ManiaLnEnd => 4,
        HitEventKind.SliderTick => 5,
        _ => 6
    };

    private static HitSoundMask ToSoundMask(int hitSound)
    {
        var mask = HitSoundMask.Normal;
        if ((hitSound & 2) != 0) mask |= HitSoundMask.Whistle;
        if ((hitSound & 4) != 0) mask |= HitSoundMask.Finish;
        if ((hitSound & 8) != 0) mask |= HitSoundMask.Clap;
        return mask;
    }

    private static SampleSet ParseSampleSet(string s)
    {
        if (int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
        {
            return v switch
            {
                1 => SampleSet.Normal,
                2 => SampleSet.Soft,
                3 => SampleSet.Drum,
                _ => SampleSet.Default
            };
        }
        return SampleSet.Default;
    }

    private static void ResolveHitSample(
        string hitSample,
        SampleSet timingPointSampleSet,
        float timingPointVolume,
        out SampleSet normalSet,
        out SampleSet additionSet,
        out float volume)
    {
        normalSet = timingPointSampleSet != SampleSet.Default ? timingPointSampleSet : SampleSet.Normal;
        additionSet = normalSet;
        volume = timingPointVolume;

        if (string.IsNullOrEmpty(hitSample))
            return;

        // Format: normalSet:additionSet:index:volume:filename
        var fields = hitSample.Split(':');
        if (fields.Length >= 1)
        {
            var nSet = ParseSampleSet(fields[0]);
            if (nSet != SampleSet.Default)
            {
                normalSet = nSet;
                additionSet = nSet;
            }
        }
        if (fields.Length >= 2)
        {
            var aSet = ParseSampleSet(fields[1]);
            if (aSet != SampleSet.Default)
                additionSet = aSet;
        }
        if (fields.Length >= 4 &&
            int.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int vol) &&
            vol > 0)
        {
            volume = Math.Clamp(vol / 100f, 0.0f, 1.0f);
        }
    }

    private static bool TryParseKeyValue(string line, out string key, out string value)
    {
        int idx = line.IndexOf(':');
        if (idx <= 0)
        {
            key = "";
            value = "";
            return false;
        }
        key = line[..idx].Trim();
        value = line[(idx + 1)..].Trim();
        return true;
    }

    private static bool TryParseTimingPoint(string line, int order, out RawTimingPoint tp)
    {
        tp = default;
        var parts = line.Split(',');
        if (parts.Length < 2)
            return false;

        if (!TryParseDouble(parts[0], out double time) || !TryParseDouble(parts[1], out double beatLength))
            return false;

        SampleSet sampleSet = SampleSet.Default;
        if (parts.Length >= 4)
            sampleSet = ParseSampleSet(parts[3]);

        int volume = -1;
        if (parts.Length >= 6 && int.TryParse(parts[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            volume = v;

        bool uninherited;
        if (parts.Length >= 7 && int.TryParse(parts[6].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int u))
            uninherited = u != 0;
        else
            uninherited = beatLength > 0.0;

        tp = new RawTimingPoint(time, beatLength, uninherited, sampleSet, volume, order);
        return true;
    }

    private static bool TryParseHitObject(string line, int order, out RawHitObject ho)
    {
        ho = default;
        var parts = line.Split(',');
        if (parts.Length < 5)
            return false;

        if (!TryParseDouble(parts[2], out double time))
            return false;
        if (!int.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int type))
            return false;
        if (!int.TryParse(parts[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hitSound))
            hitSound = 0;

        ho = new RawHitObject(time, type, hitSound, parts, order);
        return true;
    }

    private static bool TryParseDouble(string s, out double value) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
