namespace OsuBeatHitsound.Models;

/// <summary>
/// Immutable timing snapshot swapped atomically between the sync client and audio thread.
/// </summary>
public sealed record SyncSnapshot(
    bool IsPlaying,
    double AnchorSongMs,
    double AnchorHostMs,
    double Rate,
    int Generation)
{
    public static readonly SyncSnapshot Stopped = new(false, 0.0, 0.0, 1.0, 0);

    public double PredictSongMs(double hostMs)
    {
        double rate = Rate > 0.01 ? Rate : 1.0;
        return AnchorSongMs + (hostMs - AnchorHostMs) * rate;
    }
}
