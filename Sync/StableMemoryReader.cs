using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OsuBeatHitsound.Audio;
using OsuBeatHitsound.Beatmap;
using OsuBeatHitsound.Models;

namespace OsuBeatHitsound.Sync;

/// <summary>
/// Pure native, zero-dependency 32-bit osu!stable memory reader modeled on tosu's stable.ts.
/// Uses Win32 VirtualQueryEx + ReadProcessMemory with masked AOB signature scanning.
/// </summary>
public sealed class StableMemoryReader : IOsuSyncSource
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecute = 0x10;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const int ScanChunkSize = 4 * 1024 * 1024;
    private const int ScanOverlap = 64;

    private static readonly PatternDef PatBase = new("F8 01 74 04 83 65", 0);
    private static readonly PatternDef PatPlayTime = new("5E 5F 5D C3 A1 ?? ?? ?? ?? 89 ?? 04", 0);
    private static readonly PatternDef PatStatus = new("48 83 F8 04 73 1E", -0x4);
    private static readonly PatternDef PatSkinData = new("74 2C 85 FF 75 28 A1 ?? ?? ?? ?? 8D 15", 0);
    private static readonly PatternDef PatSettings = new("83 E0 20 85 C0 7E 2F", 0);
    private static readonly PatternDef PatMenuMods = new("C8 FF ?? ?? ?? ?? ?? 81 0D ?? ?? ?? ?? ?? 08 00 00", 0x9);
    private static readonly PatternDef PatRulesets = new("7D 15 A1 ?? ?? ?? ?? 85 C0", 0);

    private readonly object _syncLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pollTask;

    private string _songsOverride;
    private string _songsRoot = "";
    private string _osuDir = "";

    private IntPtr _processHandle;
    private Process? _attachedProcess;
    private StableAddresses _addrs;

    private SyncSnapshot _snapshot = SyncSnapshot.Stopped;
    private ParsedBeatmap? _currentMap;
    private ParsedBeatmap? _localTestMap;

    private volatile bool _isAttached;
    private volatile bool _isLocalTestPlaying;
    private double _rate = 1.0;
    private int _generation;

    private double _lastRawSongMs = double.NaN;
    private double _lastTimeAdvanceHostMs;
    private double _anchorSongMs;
    private double _anchorHostMs;
    private bool _timeMoving;

    private string _loadedChecksum = "";
    private string _activeScreenName = "—";
    private string _remoteTitle = "";
    private string _remoteArtist = "";
    private string _remoteVersion = "";
    private string _statusNote = "Waiting for osu!stable...";

    private int _lastStatus = -1;
    private double _lastBeatmapPollHostMs;
    private double _lastSkinPollHostMs;
    private string _lastSkinFolder = "";
    private ActiveSkinInfo? _currentSkin;

    public SyncSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);
    public ParsedBeatmap? CurrentMap => Volatile.Read(ref _currentMap);
    public ActiveSkinInfo? CurrentSkin => Volatile.Read(ref _currentSkin);
    public event Action<ActiveSkinInfo>? SkinChanged;
    public bool IsConnected => _isAttached;
    public bool IsLocalTestPlaying => _isLocalTestPlaying;
    public double CurrentRate => Volatile.Read(ref _rate);
    public string StatusNote => Volatile.Read(ref _statusNote);
    public string ActiveScreenName => Volatile.Read(ref _activeScreenName);
    public string ResolvedStorageRoot => Volatile.Read(ref _songsRoot);

    public string RemoteMapSummary
    {
        get
        {
            var map = CurrentMap;
            if (map is not null) return map.DisplayName;
            if (!string.IsNullOrWhiteSpace(_remoteTitle))
            {
                string baseName = string.IsNullOrWhiteSpace(_remoteArtist)
                    ? _remoteTitle
                    : $"{_remoteArtist} - {_remoteTitle}";
                return string.IsNullOrWhiteSpace(_remoteVersion) ? baseName : $"{baseName} [{_remoteVersion}]";
            }
            return "No beatmap loaded";
        }
    }

    public StableMemoryReader(string? songsFolderOverride = null)
    {
        _songsOverride = songsFolderOverride ?? "";
        _songsRoot = ResolveSongsFolderOverride(_songsOverride, "");
        _pollTask = Task.Run(() => RunPollLoopAsync(_cts.Token));
    }

    public void UpdateStorageOverride(string? overrideDir)
    {
        _songsOverride = overrideDir ?? "";
        string resolved = ResolveSongsFolderOverride(_songsOverride, _osuDir);
        Volatile.Write(ref _songsRoot, resolved);
        lock (_syncLock)
        {
            _loadedChecksum = "";
        }
    }

    public void StartLocalTest(string osuFilePath)
    {
        string text = File.ReadAllText(osuFilePath);
        var parsed = OsuBeatmapParser.Parse(text);
        lock (_syncLock)
        {
            _localTestMap = parsed;
            Volatile.Write(ref _currentMap, parsed);
            _isLocalTestPlaying = true;
            Volatile.Write(ref _rate, 1.0);
            double startMs = parsed.Events.Length > 0 ? Math.Max(0.0, parsed.Events[0].TimeMs - 500.0) : 0.0;
            double nowHost = BeatAudioEngine.HostNowMs();
            _anchorSongMs = startMs;
            _anchorHostMs = nowHost;
            _generation++;
            Volatile.Write(ref _snapshot, new SyncSnapshot(true, startMs, nowHost, 1.0, _generation));
            Volatile.Write(ref _statusNote, $"Local test: {Path.GetFileName(osuFilePath)}");
        }
    }

    public void StopLocalTest()
    {
        lock (_syncLock)
        {
            if (!_isLocalTestPlaying) return;
            _isLocalTestPlaying = false;
            _localTestMap = null;
            _generation++;
            Volatile.Write(ref _snapshot, new SyncSnapshot(false, 0.0, BeatAudioEngine.HostNowMs(), 1.0, _generation));
            Volatile.Write(ref _statusNote, _isAttached ? "osu!stable latched (native)" : "Waiting for osu!stable...");
        }
    }

    public static Process? FindStableProcess()
    {
        Process[] candidates;
        try
        {
            candidates = Process.GetProcessesByName("osu!");
        }
        catch
        {
            return null;
        }

        Process? matched = null;
        foreach (var proc in candidates)
        {
            bool keep = false;
            try
            {
                string? exePath = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    string? dir = Path.GetDirectoryName(exePath);
                    if (!string.IsNullOrEmpty(dir) &&
                        !File.Exists(Path.Combine(dir, "coreclr.dll")) &&
                        !File.Exists(Path.Combine(dir, "osu.Game.dll")))
                    {
                        matched = proc;
                        keep = true;
                        break;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible processes.
            }
            finally
            {
                if (!keep)
                    proc.Dispose();
            }
        }

        if (matched is not null)
        {
            foreach (var proc in candidates)
            {
                if (!ReferenceEquals(proc, matched))
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }

        return matched;
    }

    public static double RateFromStableMods(int mods)
    {
        if ((mods & 0x40) != 0 || (mods & 0x200) != 0) // DT or NC
            return 1.5;
        if ((mods & 0x100) != 0) // HT
            return 0.75;
        return 1.0;
    }

    public static int FindMaskedPattern(ReadOnlySpan<byte> haystack, byte[] pattern, bool[] mask)
    {
        int pLen = pattern.Length;
        if (pLen == 0 || haystack.Length < pLen)
            return -1;

        byte first = pattern[0];
        bool firstMask = mask[0];
        int limit = haystack.Length - pLen;

        for (int i = 0; i <= limit; i++)
        {
            if (firstMask && haystack[i] != first)
                continue;

            bool matched = true;
            for (int j = 1; j < pLen; j++)
            {
                if (mask[j] && haystack[i + j] != pattern[j])
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
                return i;
        }

        return -1;
    }

    public static ActiveSkinInfo BuildSkinInfoFromFolder(string skinName, string skinDir)
    {
        var fileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(skinDir))
        {
            try
            {
                foreach (string fullPath in Directory.EnumerateFiles(skinDir, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(fullPath).ToLowerInvariant();
                    if (ext != ".wav" && ext != ".ogg" && ext != ".mp3")
                        continue;

                    string rel = Path.GetRelativePath(skinDir, fullPath).Replace('\\', '/');
                    string key = rel.ToLowerInvariant();
                    fileMap.TryAdd(key, rel);
                    string fileName = Path.GetFileName(key);
                    if (!string.IsNullOrEmpty(fileName))
                        fileMap.TryAdd(fileName, rel);
                }
            }
            catch
            {
                // Keep whatever was enumerated.
            }
        }

        return new ActiveSkinInfo(
            string.IsNullOrWhiteSpace(skinName) ? "Default" : skinName,
            (ulong)StringComparer.OrdinalIgnoreCase.GetHashCode(skinDir),
            fileMap,
            skinDir,
            null);
    }

    public static string ProbeLiveOnce(out bool success, string? songsOverride = null)
    {
        success = false;
        var sb = new StringBuilder();
        using var proc = FindStableProcess();
        if (proc is null)
        {
            sb.AppendLine("osu!stable process (32-bit osu!.exe without coreclr.dll/osu.Game.dll) not found.");
            return sb.ToString();
        }

        string osuDir = Path.GetDirectoryName(proc.MainModule?.FileName) ?? "";
        sb.AppendLine($"PID: {proc.Id}");
        sb.AppendLine($"OsuDir: {osuDir}");

        IntPtr hProc = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, proc.Id);
        if (hProc == IntPtr.Zero)
        {
            sb.AppendLine($"OpenProcess failed: Win32 error {Marshal.GetLastWin32Error()}");
            return sb.ToString();
        }

        try
        {
            var sw = Stopwatch.StartNew();
            var addrs = ScanStablePatterns(hProc, default);
            sw.Stop();
            sb.AppendLine($"ScanTimeMs: {sw.ElapsedMilliseconds} ms");
            sb.AppendLine($"Patterns: base=0x{addrs.BaseAddr:X}, playTime=0x{addrs.PlayTimeAddr:X}, status=0x{addrs.StatusPtr:X}, skin=0x{addrs.SkinDataAddr:X}, settings=0x{addrs.SettingsClassAddr:X}, menuMods=0x{addrs.MenuModsPtr:X}, rulesets=0x{addrs.RulesetsAddr:X}");

            if (!addrs.HasCore)
            {
                sb.AppendLine("Core patterns missing (base/playTime/status).");
                return sb.ToString();
            }

            string songsRoot = ResolveSongsFolder(hProc, addrs, songsOverride, osuDir);
            sb.AppendLine($"SongsRoot: {songsRoot} (exists={Directory.Exists(songsRoot)})");

            int status = ReadInt32(hProc, ReadUInt32(hProc, addrs.StatusPtr));
            int playTime = ReadInt32(hProc, ReadUInt32(hProc, addrs.PlayTimeAddr + 0x5));
            sb.AppendLine($"Status: {status} ({MapStableStatus(status)}), PlayTimeMs: {playTime}");

            int mods = ReadActiveMods(hProc, addrs, status == 2);
            sb.AppendLine($"ModsBitmask: 0x{mods:X}, Rate: {RateFromStableMods(mods):0.00}x");

            string skinFolder = ReadSkinFolder(hProc, addrs);
            string skinDir = string.IsNullOrEmpty(skinFolder) || string.IsNullOrEmpty(osuDir)
                ? ""
                : Path.Combine(osuDir, "Skins", skinFolder);
            var skinInfo = BuildSkinInfoFromFolder(skinFolder, skinDir);
            sb.AppendLine($"ActiveSkin: {skinInfo.Name} ({skinInfo.FileMap.Count} audio mappings, exists={Directory.Exists(skinDir)})");

            var bm = ReadBeatmapMetadata(hProc, addrs);
            sb.AppendLine($"ActiveBeatmap: {bm.Artist} - {bm.Title} [{bm.Version}]");
            sb.AppendLine($"BeatmapFile: {bm.Folder}\\{bm.Filename} (checksum={bm.Checksum})");
            if (!string.IsNullOrEmpty(bm.Filename) && bm.Filename.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
            {
                string fullOsu = Path.Combine(songsRoot, bm.Folder, bm.Filename);
                if (File.Exists(fullOsu))
                {
                    var parsed = OsuBeatmapParser.Parse(File.ReadAllText(fullOsu));
                    sb.AppendLine($"ParsedBeatmap: {parsed.DisplayName} ({parsed.ModeName}), events={parsed.Events.Length}");
                }
            }

            double ramMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            sb.AppendLine($"ReaderWorkingSetMB: {ramMb:0.0} MB");

            success = true;
            return sb.ToString();
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private async Task RunPollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_isAttached)
            {
                if (!TryAttach())
                {
                    try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
            }

            try
            {
                PollOnce();
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                Detach("Waiting for osu!stable...");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        Detach("Stopped");
    }

    private bool TryAttach()
    {
        var proc = FindStableProcess();
        if (proc is null)
        {
            Volatile.Write(ref _statusNote, "Waiting for osu!stable...");
            return false;
        }

        IntPtr hProc = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, proc.Id);
        if (hProc == IntPtr.Zero)
        {
            proc.Dispose();
            Volatile.Write(ref _statusNote, "Cannot open osu!stable process");
            return false;
        }

        string osuDir = "";
        try { osuDir = Path.GetDirectoryName(proc.MainModule?.FileName) ?? ""; } catch { }

        var addrs = ScanStablePatterns(hProc, default);
        if (!addrs.HasCore)
        {
            CloseHandle(hProc);
            proc.Dispose();
            Volatile.Write(ref _statusNote, "Waiting for osu!stable to finish loading...");
            return false;
        }

        string songsRoot = ResolveSongsFolder(hProc, addrs, _songsOverride, osuDir);
        string skinFolder = ReadSkinFolder(hProc, addrs);
        ActiveSkinInfo? initialSkin = null;
        if (!string.IsNullOrEmpty(skinFolder) && !string.IsNullOrEmpty(osuDir))
        {
            string skinDir = Path.Combine(osuDir, "Skins", skinFolder);
            initialSkin = BuildSkinInfoFromFolder(skinFolder, skinDir);
        }

        lock (_syncLock)
        {
            _attachedProcess = proc;
            _processHandle = hProc;
            _addrs = addrs;
            _osuDir = osuDir;
            Volatile.Write(ref _songsRoot, songsRoot);
            _lastStatus = -1;
            _lastBeatmapPollHostMs = 0;
            _lastSkinPollHostMs = BeatAudioEngine.HostNowMs();
            _lastSkinFolder = skinFolder;
            Volatile.Write(ref _currentSkin, initialSkin);
            _isAttached = true;
            if (!_isLocalTestPlaying)
                Volatile.Write(ref _statusNote, "osu!stable latched (native)");
        }

        if (initialSkin is not null)
            SkinChanged?.Invoke(initialSkin);

        return true;
    }

    private void Detach(string reason)
    {
        lock (_syncLock)
        {
            _isAttached = false;
            _addrs = default;
            _lastStatus = -1;
            _activeScreenName = "—";

            if (_processHandle != IntPtr.Zero)
            {
                CloseHandle(_processHandle);
                _processHandle = IntPtr.Zero;
            }
            _attachedProcess?.Dispose();
            _attachedProcess = null;

            if (!_isLocalTestPlaying)
            {
                _timeMoving = false;
                _lastRawSongMs = double.NaN;
                Volatile.Write(ref _snapshot, new SyncSnapshot(false, 0.0, BeatAudioEngine.HostNowMs(), _rate, ++_generation));
                Volatile.Write(ref _statusNote, reason);
            }
        }
    }

    private void PollOnce()
    {
        IntPtr hProc;
        Process? proc;
        StableAddresses addrs;
        string osuDir;

        lock (_syncLock)
        {
            hProc = _processHandle;
            proc = _attachedProcess;
            addrs = _addrs;
            osuDir = _osuDir;
        }

        if (hProc == IntPtr.Zero || proc is null || !addrs.HasCore || proc.HasExited)
        {
            Detach("Waiting for osu!stable...");
            return;
        }

        if (_isLocalTestPlaying)
        {
            var localMap = _localTestMap;
            if (localMap is not null && localMap.Events.Length > 0)
            {
                double curSong = CurrentSnapshot.PredictSongMs(BeatAudioEngine.HostNowMs());
                if (curSong > localMap.Events[^1].TimeMs + 2000.0)
                    StopLocalTest();
            }
            return;
        }

        int status = ReadInt32(hProc, ReadUInt32(hProc, addrs.StatusPtr));
        bool statusChanged = status != _lastStatus;
        _lastStatus = status;

        // Lazily rescan missing optional patterns on screen change (some JIT methods compile later).
        if (statusChanged && !addrs.HasAllOptional)
        {
            var updated = ScanStablePatterns(hProc, addrs);
            lock (_syncLock)
            {
                _addrs = updated;
                addrs = updated;
            }
            if (string.IsNullOrWhiteSpace(_songsOverride))
                Volatile.Write(ref _songsRoot, ResolveSongsFolder(hProc, addrs, _songsOverride, osuDir));
        }

        Volatile.Write(ref _activeScreenName, MapStableStatus(status));

        double nowHostMs = BeatAudioEngine.HostNowMs();
        if (statusChanged || nowHostMs - _lastBeatmapPollHostMs >= 150.0 || string.IsNullOrEmpty(_loadedChecksum))
        {
            _lastBeatmapPollHostMs = nowHostMs;
            var bm = ReadBeatmapMetadata(hProc, addrs);
            _remoteTitle = bm.Title;
            _remoteArtist = bm.Artist;
            _remoteVersion = bm.Version;

            if (!string.IsNullOrEmpty(bm.Checksum) &&
                !string.Equals(bm.Checksum, _loadedChecksum, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(bm.Filename) &&
                bm.Filename.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
            {
                string songsRoot = Volatile.Read(ref _songsRoot);
                string fullOsu = Path.Combine(songsRoot, bm.Folder, bm.Filename);
                if (File.Exists(fullOsu))
                {
                    try
                    {
                        var parsed = OsuBeatmapParser.Parse(File.ReadAllText(fullOsu));
                        lock (_syncLock)
                        {
                            _loadedChecksum = bm.Checksum;
                            Volatile.Write(ref _currentMap, parsed);
                            _generation++;
                            Volatile.Write(ref _snapshot, new SyncSnapshot(_timeMoving, _anchorSongMs, _anchorHostMs, _rate, _generation));
                        }
                    }
                    catch
                    {
                        // Retry on next poll.
                    }
                }
            }
        }

        // Poll active skin every ~500 ms.
        if (addrs.SkinDataAddr != 0 && nowHostMs - _lastSkinPollHostMs >= 500.0)
        {
            _lastSkinPollHostMs = nowHostMs;
            string skinFolder = ReadSkinFolder(hProc, addrs);
            if (!string.IsNullOrEmpty(skinFolder) && !string.Equals(skinFolder, _lastSkinFolder, StringComparison.Ordinal))
            {
                string skinDir = Path.Combine(osuDir, "Skins", skinFolder);
                var skinInfo = BuildSkinInfoFromFolder(skinFolder, skinDir);
                lock (_syncLock)
                {
                    _lastSkinFolder = skinFolder;
                    Volatile.Write(ref _currentSkin, skinInfo);
                }
                SkinChanged?.Invoke(skinInfo);
            }
        }

        bool isPlaying = status == 2;
        if (isPlaying)
        {
            int mods = ReadActiveMods(hProc, addrs, inPlay: true);
            Volatile.Write(ref _rate, RateFromStableMods(mods));

            int playTimeMs = ReadInt32(hProc, ReadUInt32(hProc, addrs.PlayTimeAddr + 0x5));
            FeedSongTime(playTimeMs, nowHostMs);
        }
        else
        {
            int mods = ReadActiveMods(hProc, addrs, inPlay: false);
            Volatile.Write(ref _rate, RateFromStableMods(mods));
            StopClock();
        }
    }

    private void StopClock()
    {
        lock (_syncLock)
        {
            if (_timeMoving || _snapshot.IsPlaying)
            {
                _timeMoving = false;
                _lastRawSongMs = double.NaN;
                Volatile.Write(ref _snapshot, new SyncSnapshot(false, _anchorSongMs, BeatAudioEngine.HostNowMs(), _rate, ++_generation));
            }
        }
    }

    private void FeedSongTime(double rawSongMs, double hostNowMs)
    {
        lock (_syncLock)
        {
            if (_isLocalTestPlaying) return;

            bool advanced = double.IsNaN(_lastRawSongMs) || Math.Abs(rawSongMs - _lastRawSongMs) > 0.001;
            if (advanced)
            {
                _lastRawSongMs = rawSongMs;
                _lastTimeAdvanceHostMs = hostNowMs;
            }
            else if (_timeMoving && hostNowMs - _lastTimeAdvanceHostMs > 65.0)
            {
                _timeMoving = false;
                _generation++;
                Volatile.Write(ref _snapshot, new SyncSnapshot(false, _anchorSongMs, hostNowMs, _rate, _generation));
                return;
            }

            if (!advanced)
                return;

            double rate = Volatile.Read(ref _rate);
            if (rate <= 0.05) rate = 1.0;

            if (!_timeMoving)
            {
                _timeMoving = true;
                _anchorSongMs = rawSongMs;
                _anchorHostMs = hostNowMs;
                _generation++;
                Volatile.Write(ref _snapshot, new SyncSnapshot(true, _anchorSongMs, _anchorHostMs, rate, _generation));
                return;
            }

            double predSongMs = _anchorSongMs + (hostNowMs - _anchorHostMs) * rate;
            double error = rawSongMs - predSongMs;

            if (Math.Abs(error) > 40.0 || rawSongMs < predSongMs - 15.0)
            {
                _anchorSongMs = rawSongMs;
                _anchorHostMs = hostNowMs;
                _generation++;
                Volatile.Write(ref _snapshot, new SyncSnapshot(true, _anchorSongMs, _anchorHostMs, rate, _generation));
            }
            else
            {
                _anchorSongMs += error * 0.15;
                Volatile.Write(ref _snapshot, new SyncSnapshot(true, _anchorSongMs, _anchorHostMs, rate, _generation));
            }
        }
    }

    private static string MapStableStatus(int status) => status switch
    {
        0 => "Menu",
        1 => "Editor",
        2 => "Play",
        3 => "Exit",
        4 => "EditorSelect",
        5 => "SongSelect",
        6 => "SelectDrawings",
        7 => "Results",
        10 => "Direct",
        11 => "MultiSelect",
        12 => "MultiLobby",
        13 => "Results",
        14 => "MultiSelect",
        15 => "OffsetSetup",
        _ => $"State {status}"
    };

    private static string ResolveSongsFolder(IntPtr hProc, StableAddresses addrs, string? overrideDir, string osuDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return ResolveSongsFolderOverride(overrideDir, osuDir);

        // 1. Memory: settingsClassAddr -> +0x8 -> +0xB8 -> +0x4
        if (addrs.SettingsClassAddr != 0)
        {
            uint p1 = ReadUInt32(hProc, addrs.SettingsClassAddr + 0x8);
            uint p2 = ReadUInt32(hProc, p1 + 0xB8);
            uint strPtr = ReadUInt32(hProc, p2 + 0x4);
            string memPath = ReadSharpString32(hProc, strPtr);
            if (!string.IsNullOrWhiteSpace(memPath))
            {
                string full = Path.IsPathRooted(memPath)
                    ? memPath
                    : (string.IsNullOrEmpty(osuDir) ? memPath : Path.Combine(osuDir, memPath));
                if (Directory.Exists(full))
                    return full;
            }
        }

        // 2. osu!.<user>.cfg BeatmapDirectory
        if (!string.IsNullOrEmpty(osuDir) && Directory.Exists(osuDir))
        {
            try
            {
                foreach (string cfg in Directory.EnumerateFiles(osuDir, "osu!.*.cfg"))
                {
                    foreach (string rawLine in File.ReadLines(cfg))
                    {
                        string line = rawLine.Trim();
                        if (line.StartsWith("BeatmapDirectory", StringComparison.OrdinalIgnoreCase))
                        {
                            int eq = line.IndexOf('=');
                            if (eq > 0)
                            {
                                string val = line[(eq + 1)..].Trim();
                                string full = Path.IsPathRooted(val) ? val : Path.Combine(osuDir, val);
                                if (Directory.Exists(full))
                                    return full;
                            }
                        }
                    }
                }
            }
            catch { }

            string defSongs = Path.Combine(osuDir, "Songs");
            if (Directory.Exists(defSongs))
                return defSongs;
        }

        return string.IsNullOrEmpty(osuDir) ? "" : Path.Combine(osuDir, "Songs");
    }

    private static string ResolveSongsFolderOverride(string? overrideDir, string osuDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            string trimmed = overrideDir.Trim().Trim('"');
            if (Directory.Exists(trimmed))
                return trimmed;
        }
        return string.IsNullOrEmpty(osuDir) ? "" : Path.Combine(osuDir, "Songs");
    }

    private readonly record struct StableBeatmapMeta(string Checksum, string Filename, string Folder, string Artist, string Title, string Version);

    private static StableBeatmapMeta ReadBeatmapMetadata(IntPtr hProc, StableAddresses addrs)
    {
        uint beatmapAddr = ReadPointer32(hProc, addrs.BaseAddr - 0xC);
        if (beatmapAddr == 0)
            return new StableBeatmapMeta("", "", "", "", "", "");

        string checksum = ReadSharpString32(hProc, ReadUInt32(hProc, beatmapAddr + 0x6C));
        string filename = ReadSharpString32(hProc, ReadUInt32(hProc, beatmapAddr + 0x90));
        string folder = ReadSharpString32(hProc, ReadUInt32(hProc, beatmapAddr + 0x78));
        string artist = ReadSharpString32(hProc, ReadUInt32(hProc, beatmapAddr + 0x18));
        string title = ReadSharpString32(hProc, ReadUInt32(hProc, beatmapAddr + 0x24));
        string version = ReadSharpString32(hProc, ReadUInt32(hProc, beatmapAddr + 0xAC));
        return new StableBeatmapMeta(checksum, filename, folder, artist, title, version);
    }

    private static string ReadSkinFolder(IntPtr hProc, StableAddresses addrs)
    {
        if (addrs.SkinDataAddr == 0) return "";
        uint skinOsuAddr = ReadUInt32(hProc, addrs.SkinDataAddr + 0x7);
        if (skinOsuAddr == 0) return "";
        uint skinOsuBase = ReadUInt32(hProc, skinOsuAddr);
        if (skinOsuBase == 0) return "";
        return ReadSharpString32(hProc, ReadUInt32(hProc, skinOsuBase + 0x44));
    }

    private static int ReadActiveMods(IntPtr hProc, StableAddresses addrs, bool inPlay)
    {
        if (inPlay && addrs.RulesetsAddr != 0)
        {
            uint ruleset = ReadUInt32(hProc, ReadUInt32(hProc, addrs.RulesetsAddr - 0xB) + 0x4);
            if (ruleset != 0)
            {
                uint gameplayBase = ReadUInt32(hProc, ruleset + 0x64);
                uint scoreBase = ReadUInt32(hProc, gameplayBase + 0x38);
                uint modsObj = ReadUInt32(hProc, scoreBase + 0x1C);
                if (modsObj != 0)
                    return ReadInt32(hProc, modsObj + 0xC) ^ ReadInt32(hProc, modsObj + 0x8);
            }
        }

        if (addrs.MenuModsPtr != 0)
            return ReadInt32(hProc, ReadUInt32(hProc, addrs.MenuModsPtr));

        return 0;
    }

    // ==================== Single-Pass 32-bit Masked AOB Scanner ====================

    private static StableAddresses ScanStablePatterns(IntPtr hProc, StableAddresses existing)
    {
        var result = existing;
        uint address = 0x10000;
        int mbiSize = Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
        byte[] chunk = new byte[ScanChunkSize + ScanOverlap];

        while (address < 0xFFFF0000u && VirtualQueryEx(hProc, (IntPtr)address, out var mbi, (nuint)mbiSize) != 0)
        {
            ulong regionBase = (ulong)mbi.BaseAddress;
            ulong regionSize = (ulong)mbi.RegionSize;
            if (regionSize == 0 || regionBase >= 0xFFFF0000UL)
                break;

            uint prot = mbi.Protect & 0xFF;
            bool committed = mbi.State == MemCommit;
            bool scannable = (mbi.Protect & PageGuard) == 0 &&
                             (mbi.Protect & PageNoAccess) == 0 &&
                             (prot == PageExecuteReadWrite || prot == PageExecuteRead || prot == PageExecute || prot == PageReadWrite);

            if (committed && scannable)
            {
                ulong offset = 0;
                while (offset < regionSize)
                {
                    ulong remaining = regionSize - offset;
                    int toRead = (int)Math.Min((ulong)ScanChunkSize, remaining);
                    int overlapRead = (int)Math.Min((ulong)(toRead + ScanOverlap), remaining);

                    if (ReadBytes(hProc, (uint)(regionBase + offset), chunk, overlapRead, out int bytesRead) && bytesRead >= 6)
                    {
                        var span = chunk.AsSpan(0, bytesRead);
                        uint blockBase = (uint)(regionBase + offset);

                        TryFind(span, blockBase, PatBase, ref result.BaseAddr);
                        TryFind(span, blockBase, PatPlayTime, ref result.PlayTimeAddr);
                        TryFind(span, blockBase, PatStatus, ref result.StatusPtr);
                        TryFind(span, blockBase, PatSkinData, ref result.SkinDataAddr);
                        TryFind(span, blockBase, PatSettings, ref result.SettingsClassAddr);
                        TryFind(span, blockBase, PatMenuMods, ref result.MenuModsPtr);
                        TryFind(span, blockBase, PatRulesets, ref result.RulesetsAddr);

                        if (result.HasCore && result.HasAllOptional)
                            return result;
                    }

                    offset += (ulong)toRead;
                }
            }

            ulong next = regionBase + regionSize;
            if (next <= regionBase || next >= 0xFFFF0000UL)
                break;
            address = (uint)next;
        }

        return result;
    }

    private static void TryFind(ReadOnlySpan<byte> span, uint blockBase, PatternDef pat, ref uint target)
    {
        if (target != 0) return;
        int idx = FindMaskedPattern(span, pat.Bytes, pat.Mask);
        if (idx >= 0)
            target = (uint)(blockBase + idx + pat.Offset);
    }

    private sealed class PatternDef
    {
        public byte[] Bytes { get; }
        public bool[] Mask { get; }
        public int Offset { get; }

        public PatternDef(string pattern, int offset)
        {
            Offset = offset;
            string[] tokens = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Bytes = new byte[tokens.Length];
            Mask = new bool[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i] == "??" || tokens[i] == "?")
                {
                    Bytes[i] = 0;
                    Mask[i] = false;
                }
                else
                {
                    Bytes[i] = byte.Parse(tokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    Mask[i] = true;
                }
            }
        }
    }

    private struct StableAddresses
    {
        public uint BaseAddr;
        public uint PlayTimeAddr;
        public uint StatusPtr;
        public uint SkinDataAddr;
        public uint SettingsClassAddr;
        public uint MenuModsPtr;
        public uint RulesetsAddr;

        public readonly bool HasCore => BaseAddr != 0 && PlayTimeAddr != 0 && StatusPtr != 0;
        public readonly bool HasAllOptional => SkinDataAddr != 0 && SettingsClassAddr != 0 && MenuModsPtr != 0 && RulesetsAddr != 0;
    }

    // ==================== 32-bit P/Invoke Memory Helpers ====================

    private static unsafe bool ReadBytes(IntPtr hProc, uint address, byte[] buffer, int size, out int bytesRead)
    {
        bytesRead = 0;
        if (address < 0x10000 || size <= 0) return false;
        fixed (byte* p = buffer)
        {
            bool ok = ReadProcessMemory(hProc, (IntPtr)address, p, size, out nint read);
            bytesRead = (int)read;
            return ok && bytesRead > 0;
        }
    }

    private static unsafe uint ReadUInt32(IntPtr hProc, uint address)
    {
        if (address < 0x10000) return 0;
        uint value = 0;
        return ReadProcessMemory(hProc, (IntPtr)address, &value, 4, out nint read) && read == 4 ? value : 0;
    }

    private static uint ReadPointer32(IntPtr hProc, uint address) =>
        ReadUInt32(hProc, ReadUInt32(hProc, address));

    private static unsafe int ReadInt32(IntPtr hProc, uint address)
    {
        if (address < 0x10000) return 0;
        int value = 0;
        return ReadProcessMemory(hProc, (IntPtr)address, &value, 4, out nint read) && read == 4 ? value : 0;
    }

    // .NET Framework 32-bit System.String: length at +4, UTF-16LE chars at +8
    private static unsafe string ReadSharpString32(IntPtr hProc, uint strPtr)
    {
        if (strPtr < 0x10000) return "";
        int len = ReadInt32(hProc, strPtr + 4);
        if (len <= 0 || len > 512) return "";
        int byteCount = len * 2;
        byte[] buf = new byte[byteCount];
        fixed (byte* p = buf)
        {
            if (!ReadProcessMemory(hProc, (IntPtr)(strPtr + 8), p, byteCount, out nint read) || read != byteCount)
                return "";
        }
        return Encoding.Unicode.GetString(buf);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _pollTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        Detach("Stopped");
        _cts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, void* lpBuffer, nint nSize, out nint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, nuint dwLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
