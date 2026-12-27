using OsuBeatHitsound.Models;

namespace OsuBeatHitsound.Sync;

public interface IOsuSyncSource : IDisposable
{
    SyncSnapshot CurrentSnapshot { get; }
    ParsedBeatmap? CurrentMap { get; }
    ActiveSkinInfo? CurrentSkin { get; }
    event Action<ActiveSkinInfo>? SkinChanged;
    bool IsConnected { get; }
    bool IsLocalTestPlaying { get; }
    double CurrentRate { get; }
    string StatusNote { get; }
    string ActiveScreenName { get; }
    string ResolvedStorageRoot { get; }
    string RemoteMapSummary { get; }
    void UpdateStorageOverride(string? overrideDir);
    void StartLocalTest(string osuFilePath);
    void StopLocalTest();
}
