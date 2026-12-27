using System.Text.Json;

namespace OsuBeatHitsound.Models;

public sealed class AppSettings
{
    public const string ClientLazer = "osu!lazer";
    public const string ClientStable = "osu!stable";

    public static readonly string[] AvailableClients =
    [
        ClientLazer,
        ClientStable
    ];

    public const string KitActiveSkin = "Active osu! Skin";
    public const string KitAdofaiCrisp = "ADOFAI Crisp";
    public const string KitClassicSoft = "Classic Soft";
    public const string KitWoodblock = "Woodblock";
    public const string KitCustomWav = "Custom WAV";

    public static readonly string[] AvailableKits =
    [
        KitActiveSkin,
        KitAdofaiCrisp,
        KitClassicSoft,
        KitWoodblock,
        KitCustomWav
    ];

    public string ClientTarget { get; set; } = ClientLazer;
    public string OsuFilesFolderOverride { get; set; } = "";
    public string OsuStableSongsFolderOverride { get; set; } = "";

    /// <summary>
    /// Positive values play hitsounds earlier (read-ahead latency compensation).
    /// Negative values delay hitsounds.
    /// Range: -150.0 to +150.0 ms.
    /// </summary>
    public double ReadAheadMs { get; set; } = 0.0;

    public float MasterVolume { get; set; } = 0.85f;
    public bool Enabled { get; set; } = true;
    public string SoundKit { get; set; } = KitActiveSkin;
    public string CustomWavFolder { get; set; } = "";
    public bool UniformTickMode { get; set; } = false;

    public bool PlaySliderRepeats { get; set; } = false;
    public bool PlaySliderTails { get; set; } = false;
    public bool PlaySliderTicks { get; set; } = false;
    public bool PlayManiaLnReleases { get; set; } = true;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string SettingsPath =>
        Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            string path = SettingsPath;
            if (!File.Exists(path))
                return new AppSettings();

            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded is null)
                return new AppSettings();

            loaded.Clamp();
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Clamp();
            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore settings write failures (e.g., read-only directory).
        }
    }

    public void Clamp()
    {
        ReadAheadMs = Math.Clamp(ReadAheadMs, -150.0, 150.0);
        MasterVolume = Math.Clamp(MasterVolume, 0.0f, 1.0f);
        if (string.IsNullOrWhiteSpace(ClientTarget) || !AvailableClients.Contains(ClientTarget))
            ClientTarget = ClientLazer;
        if (string.IsNullOrWhiteSpace(SoundKit) || !AvailableKits.Contains(SoundKit))
            SoundKit = KitActiveSkin;
    }

    public AppSettings Clone() => new()
    {
        ClientTarget = ClientTarget,
        OsuFilesFolderOverride = OsuFilesFolderOverride,
        OsuStableSongsFolderOverride = OsuStableSongsFolderOverride,
        ReadAheadMs = ReadAheadMs,
        MasterVolume = MasterVolume,
        Enabled = Enabled,
        SoundKit = SoundKit,
        CustomWavFolder = CustomWavFolder,
        UniformTickMode = UniformTickMode,
        PlaySliderRepeats = PlaySliderRepeats,
        PlaySliderTails = PlaySliderTails,
        PlaySliderTicks = PlaySliderTicks,
        PlayManiaLnReleases = PlayManiaLnReleases
    };
}
