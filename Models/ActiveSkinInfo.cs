namespace OsuBeatHitsound.Models;

public sealed record ActiveSkinInfo(
    string Name,
    ulong SkinPtr,
    IReadOnlyDictionary<string, string> FileMap,
    string FilesRoot,
    string? LazerResourcesDllPath);
