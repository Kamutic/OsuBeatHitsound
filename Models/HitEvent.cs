namespace OsuBeatHitsound.Models;

public enum HitEventKind : byte
{
    Note = 0,
    SliderHead = 1,
    SliderRepeat = 2,
    SliderTail = 3,
    SliderTick = 4,
    ManiaLnEnd = 5
}

[Flags]
public enum HitSoundMask : byte
{
    None = 0,
    Normal = 1,
    Whistle = 2,
    Finish = 4,
    Clap = 8
}

public enum SampleSet : byte
{
    Default = 0,
    Normal = 1,
    Soft = 2,
    Drum = 3
}

public readonly record struct HitEvent(
    double TimeMs,
    HitSoundMask SoundMask,
    SampleSet NormalSet,
    SampleSet AdditionSet,
    float Volume,
    HitEventKind Kind);

public sealed class ParsedBeatmap
{
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Version { get; init; } = "";
    public int Mode { get; init; }
    public double SliderMultiplier { get; init; } = 1.4;
    public double SliderTickRate { get; init; } = 1.0;
    public HitEvent[] Events { get; init; } = [];

    public string ModeName => Mode switch
    {
        0 => "osu!standard",
        1 => "osu!taiko",
        2 => "osu!catch",
        3 => "osu!mania",
        _ => $"Mode {Mode}"
    };

    public string DisplayName
    {
        get
        {
            string baseName = string.IsNullOrWhiteSpace(Artist)
                ? Title
                : $"{Artist} - {Title}";
            if (string.IsNullOrWhiteSpace(baseName))
                baseName = "Untitled Beatmap";
            return string.IsNullOrWhiteSpace(Version) ? baseName : $"{baseName} [{Version}]";
        }
    }
}
