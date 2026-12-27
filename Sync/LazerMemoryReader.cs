using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OsuBeatHitsound.Audio;
using OsuBeatHitsound.Beatmap;
using OsuBeatHitsound.Models;

namespace OsuBeatHitsound.Sync;

/// <summary>
/// Pure native, zero-dependency osu!lazer memory reader modeled on tosu's pattern scanner.
/// Uses Win32 VirtualQueryEx + ReadProcessMemory only (zero NuGet packages, zero web server,
/// zero tosu.exe). Supports an optional offsets.json file beside the executable using tosu's
/// schema so future osu!lazer updates can be updated without recompiling.
/// </summary>
public sealed class LazerMemoryReader : IOsuSyncSource
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageGuard = 0x100;
    private const uint PageNoAccess = 0x01;
    private const int ScanChunkSize = 4 * 1024 * 1024; // 4 MB

    // Anchor: ScalingContainerTargetDrawSize Vector2 (1,1,1024,768) in OsuGame
    private static readonly byte[] AnchorPattern =
        [0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x80, 0x44, 0x00, 0x00, 0x40, 0x44];

    private static readonly int[] AnchorDeltas = [0x24, 0x28, 0x2C, 0x20, 0x30, 0x1C, 0x34];

    private readonly object _syncLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pollTask;
    private readonly LazerOffsets _offsets;

    private string _filesRootOverride;
    private string _filesRoot = "";

    private IntPtr _processHandle;
    private Process? _attachedProcess;
    private ulong _gameBaseAddr;
    private ulong _cachedGameBaseVtable;
    private ulong _cachedApiPtr;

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

    // Rate estimator ring buffer (last ~150 ms of advancing clock samples)
    private readonly (double HostMs, double SongMs)[] _rateSamples = new (double, double)[16];
    private int _rateSampleHead;
    private int _rateSampleCount;

    private string _loadedHash = "";
    private string _activeScreenName = "—";
    private string _remoteTitle = "";
    private string _remoteArtist = "";
    private string _remoteVersion = "";
    private string _statusNote = "Waiting for osu!lazer...";

    private double _lastBeatmapPollHostMs;
    private double _lastSkinPollHostMs;
    private ulong _lastScreenAddr;
    private ulong _lastSkinPtr;
    private string _lastSkinName = "";
    private string? _lazerResourcesDllPath;
    private ActiveSkinInfo? _currentSkin;
    private bool _wasPlaying;

    public SyncSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);
    public ParsedBeatmap? CurrentMap => Volatile.Read(ref _currentMap);
    public ActiveSkinInfo? CurrentSkin => Volatile.Read(ref _currentSkin);
    public event Action<ActiveSkinInfo>? SkinChanged;
    public bool IsConnected => _isAttached;
    public bool IsLocalTestPlaying => _isLocalTestPlaying;
    public double CurrentRate => Volatile.Read(ref _rate);
    public string StatusNote => Volatile.Read(ref _statusNote);
    public string ActiveScreenName => Volatile.Read(ref _activeScreenName);
    public string ResolvedFilesRoot => Volatile.Read(ref _filesRoot);
    public string ResolvedStorageRoot => ResolvedFilesRoot;
    public void UpdateStorageOverride(string? overrideDir) => UpdateFilesRootOverride(overrideDir);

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

    public LazerMemoryReader(string? filesRootOverride = null)
    {
        _offsets = LazerOffsets.LoadOrDefault();
        _filesRootOverride = filesRootOverride ?? "";
        _filesRoot = ResolveLazerFilesRoot(_filesRootOverride);
        _pollTask = Task.Run(() => RunPollLoopAsync(_cts.Token));
    }

    public void UpdateFilesRootOverride(string? overrideDir)
    {
        _filesRootOverride = overrideDir ?? "";
        string resolved = ResolveLazerFilesRoot(_filesRootOverride);
        Volatile.Write(ref _filesRoot, resolved);
        lock (_syncLock)
        {
            _loadedHash = "";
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
            Volatile.Write(ref _statusNote, _isAttached ? "osu!lazer latched (native)" : "Waiting for osu!lazer...");
        }
    }

    public static string ResolveLazerFilesRoot(string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            string trimmed = overrideDir.Trim().Trim('"');
            if (Directory.Exists(trimmed))
            {
                string sub = Path.Combine(trimmed, "files");
                return Directory.Exists(sub) ? sub : trimmed;
            }
        }

        string appDataOsu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "osu");
        string storageIni = Path.Combine(appDataOsu, "storage.ini");
        try
        {
            if (File.Exists(storageIni))
            {
                foreach (string rawLine in File.ReadLines(storageIni))
                {
                    string line = rawLine.Trim();
                    if (line.StartsWith("FullPath", StringComparison.OrdinalIgnoreCase))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                        {
                            string fullPath = line[(eq + 1)..].Trim();
                            if (!string.IsNullOrEmpty(fullPath))
                            {
                                string filesDir = Path.Combine(fullPath, "files");
                                if (Directory.Exists(filesDir))
                                    return filesDir;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall through to default AppData path.
        }

        return Path.Combine(appDataOsu, "files");
    }

    public static string? TryFindBeatmapFile(string filesRoot, string hash)
    {
        if (string.IsNullOrWhiteSpace(filesRoot) || string.IsNullOrWhiteSpace(hash))
            return null;

        string h = hash.Trim().ToLowerInvariant();
        if (h.Length < 4)
            return null;

        string candidate = Path.Combine(filesRoot, h[..1], h[..2], h);
        return File.Exists(candidate) ? candidate : null;
    }

    public static Process? FindLazerProcess()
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
                        (File.Exists(Path.Combine(dir, "coreclr.dll")) || File.Exists(Path.Combine(dir, "osu.Game.dll"))))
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

    /// <summary>
    /// Runs a single live native scan + read diagnostic against running osu!.exe.
    /// </summary>
    public static string ProbeLiveOnce(out bool success, string? filesRootOverride = null)
    {
        success = false;
        var sb = new StringBuilder();
        using var proc = FindLazerProcess();
        if (proc is null)
        {
            sb.AppendLine("osu!lazer process (osu!.exe with coreclr.dll/osu.Game.dll) not found.");
            return sb.ToString();
        }

        var offsets = LazerOffsets.LoadOrDefault();
        string filesRoot = ResolveLazerFilesRoot(filesRootOverride);
        sb.AppendLine($"PID: {proc.Id}");
        sb.AppendLine($"OffsetsVersion: {offsets.OsuVersion}");
        sb.AppendLine($"FilesRoot (config): {filesRoot} (exists={Directory.Exists(filesRoot)})");

        IntPtr hProc = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, proc.Id);
        if (hProc == IntPtr.Zero)
        {
            sb.AppendLine($"OpenProcess failed: Win32 error {Marshal.GetLastWin32Error()}");
            return sb.ToString();
        }

        try
        {
            var sw = Stopwatch.StartNew();
            ulong gameBase = FindGameBaseAddress(hProc, offsets, out ulong vtableVal, out ulong apiPtr, out int matchCount);
            sw.Stop();
            sb.AppendLine($"AnchorMatches: {matchCount} (scan {sw.ElapsedMilliseconds} ms)");

            if (gameBase == 0)
            {
                sb.AppendLine("GameBase scan FAILED.");
                return sb.ToString();
            }

            sb.AppendLine($"OsuGame: 0x{gameBase:X} (vtableVal={vtableVal} / 0x{vtableVal:X}, api=0x{apiPtr:X})");

            string memBasePath = ReadMemoryBasePath(hProc, gameBase, offsets);
            if (!string.IsNullOrEmpty(memBasePath))
            {
                string memFiles = Path.Combine(memBasePath, "files");
                sb.AppendLine($"FilesRoot (memory): {memFiles} (exists={Directory.Exists(memFiles)})");
                if (Directory.Exists(memFiles))
                    filesRoot = memFiles;
            }

            string? resDllPath = TryGetResourcesDllPath(proc);
            var skinInfo = ReadActiveSkin(hProc, gameBase, offsets, filesRoot, resDllPath);
            if (skinInfo is not null)
            {
                sb.AppendLine($"ActiveSkin: {skinInfo.Name} ({skinInfo.FileMap.Count} audio mappings, ResourcesDll={(resDllPath is not null ? "found" : "missing")})");
                var skinBank = SoundBank.CreateFromActiveSkin(48000, skinInfo);
                sb.AppendLine($"SkinSoundBank: {skinBank.LoadedSummary}");
            }
            else
            {
                sb.AppendLine("ActiveSkin: <unavailable>");
            }

            ulong screenAddr = ReadCurrentScreen(hProc, gameBase, offsets, out int stackCount);
            string screenName = ClassifyScreen(hProc, gameBase, screenAddr, offsets, out bool isPlaying);
            sb.AppendLine($"ScreenStackCount: {stackCount}, TopScreen: 0x{screenAddr:X} ({screenName}, IsPlaying={isPlaying})");

            double currentTimeMs = ReadCurrentTimeMs(hProc, gameBase, offsets);
            sb.AppendLine($"CurrentTimeMs: {currentTimeMs:0.0} ms");

            var bm = ReadBeatmapMetadata(hProc, gameBase, offsets);
            sb.AppendLine($"ActiveBeatmap: {bm.Artist} - {bm.Title} [{bm.Version}]");
            sb.AppendLine($"BeatmapHash: {(string.IsNullOrEmpty(bm.Hash) ? "<empty>" : bm.Hash)}");

            if (!string.IsNullOrEmpty(bm.Hash))
            {
                string? osuPath = TryFindBeatmapFile(filesRoot, bm.Hash);
                sb.AppendLine($"BeatmapFile: {osuPath ?? "<not found on disk>"}");
                if (osuPath is not null)
                {
                    var parsed = OsuBeatmapParser.Parse(File.ReadAllText(osuPath));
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
                Detach("Waiting for osu!lazer...");
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        Detach("Stopped");
    }

    private bool TryAttach()
    {
        var proc = FindLazerProcess();
        if (proc is null)
        {
            Volatile.Write(ref _statusNote, "Waiting for osu!lazer...");
            return false;
        }

        IntPtr hProc = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, proc.Id);
        if (hProc == IntPtr.Zero)
        {
            proc.Dispose();
            Volatile.Write(ref _statusNote, "Cannot open osu!lazer process");
            return false;
        }

        ulong gameBase = FindGameBaseAddress(hProc, _offsets, out ulong vtableVal, out ulong apiPtr, out _);
        if (gameBase == 0)
        {
            CloseHandle(hProc);
            proc.Dispose();
            Volatile.Write(ref _statusNote, "Waiting for osu!lazer to finish loading...");
            return false;
        }

        // Prefer live memory files path if valid and user didn't set an explicit override.
        if (string.IsNullOrWhiteSpace(_filesRootOverride))
        {
            string memBase = ReadMemoryBasePath(hProc, gameBase, _offsets);
            if (!string.IsNullOrEmpty(memBase))
            {
                string memFiles = Path.Combine(memBase, "files");
                if (Directory.Exists(memFiles))
                    Volatile.Write(ref _filesRoot, memFiles);
            }
        }

        string? resDll = TryGetResourcesDllPath(proc);
        ActiveSkinInfo? initialSkin = ReadActiveSkin(hProc, gameBase, _offsets, Volatile.Read(ref _filesRoot), resDll);

        lock (_syncLock)
        {
            _attachedProcess = proc;
            _processHandle = hProc;
            _gameBaseAddr = gameBase;
            _cachedGameBaseVtable = vtableVal;
            _cachedApiPtr = apiPtr;
            _lazerResourcesDllPath = resDll;
            _lastScreenAddr = 0;
            _lastBeatmapPollHostMs = 0;
            _lastSkinPollHostMs = BeatAudioEngine.HostNowMs();
            _lastSkinPtr = initialSkin?.SkinPtr ?? 0;
            _lastSkinName = initialSkin?.Name ?? "";
            Volatile.Write(ref _currentSkin, initialSkin);
            _wasPlaying = false;
            ResetRateEstimator();
            _isAttached = true;
            if (!_isLocalTestPlaying)
                Volatile.Write(ref _statusNote, "osu!lazer latched (native)");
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
            _gameBaseAddr = 0;
            _cachedGameBaseVtable = 0;
            _cachedApiPtr = 0;
            _lastScreenAddr = 0;
            _wasPlaying = false;
            _activeScreenName = "—";
            ResetRateEstimator();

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
        ulong gameBase;
        ulong cachedVtable;
        ulong cachedApi;

        lock (_syncLock)
        {
            hProc = _processHandle;
            proc = _attachedProcess;
            gameBase = _gameBaseAddr;
            cachedVtable = _cachedGameBaseVtable;
            cachedApi = _cachedApiPtr;
        }

        if (hProc == IntPtr.Zero || proc is null || gameBase == 0 || proc.HasExited)
        {
            Detach("Waiting for osu!lazer...");
            return;
        }

        // Fast validation: verify OsuGame vtable & API pointer (handles GC compaction).
        if (!ValidateGameBaseFast(hProc, gameBase, cachedVtable, cachedApi, _offsets))
        {
            ulong rescanned = FindGameBaseAddress(hProc, _offsets, out ulong newVtable, out ulong newApi, out _);
            if (rescanned == 0)
            {
                Detach("Re-latching osu!lazer...");
                return;
            }
            lock (_syncLock)
            {
                _gameBaseAddr = rescanned;
                _cachedGameBaseVtable = newVtable;
                _cachedApiPtr = newApi;
                gameBase = rescanned;
                _lastScreenAddr = 0;
            }
        }

        // Handle local test completion watchdog.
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

        ulong screenAddr = ReadCurrentScreen(hProc, gameBase, _offsets, out _);
        bool screenChanged = screenAddr != _lastScreenAddr;
        _lastScreenAddr = screenAddr;

        string screenName = ClassifyScreen(hProc, gameBase, screenAddr, _offsets, out bool isPlaying);
        Volatile.Write(ref _activeScreenName, screenName);

        // Poll active beatmap metadata/hash every ~150 ms or on screen change.
        double nowHostMs = BeatAudioEngine.HostNowMs();
        if (screenChanged || nowHostMs - _lastBeatmapPollHostMs >= 150.0 || string.IsNullOrEmpty(_loadedHash))
        {
            _lastBeatmapPollHostMs = nowHostMs;
            var bm = ReadBeatmapMetadata(hProc, gameBase, _offsets);
            _remoteTitle = bm.Title;
            _remoteArtist = bm.Artist;
            _remoteVersion = bm.Version;

            if (!string.IsNullOrEmpty(bm.Hash) && !string.Equals(bm.Hash, _loadedHash, StringComparison.OrdinalIgnoreCase))
            {
                string filesRoot = Volatile.Read(ref _filesRoot);
                string? osuPath = TryFindBeatmapFile(filesRoot, bm.Hash);
                if (osuPath is not null)
                {
                    try
                    {
                        var parsed = OsuBeatmapParser.Parse(File.ReadAllText(osuPath));
                        lock (_syncLock)
                        {
                            _loadedHash = bm.Hash;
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
                else
                {
                    _loadedHash = "";
                }
            }
        }

        // Poll active skin every ~500 ms to detect live skin switches.
        if (nowHostMs - _lastSkinPollHostMs >= 500.0)
        {
            _lastSkinPollHostMs = nowHostMs;
            ulong curSkinPtr = PeekActiveSkinPtr(hProc, gameBase, _offsets, out string curSkinName);
            if (curSkinPtr >= 0x10000 && (curSkinPtr != _lastSkinPtr || !string.Equals(curSkinName, _lastSkinName, StringComparison.Ordinal)))
            {
                var updatedSkin = ReadActiveSkin(hProc, gameBase, _offsets, Volatile.Read(ref _filesRoot), _lazerResourcesDllPath);
                if (updatedSkin is not null)
                {
                    lock (_syncLock)
                    {
                        _lastSkinPtr = updatedSkin.SkinPtr;
                        _lastSkinName = updatedSkin.Name;
                        Volatile.Write(ref _currentSkin, updatedSkin);
                    }
                    SkinChanged?.Invoke(updatedSkin);
                }
            }
        }

        if (isPlaying)
        {
            if (!_wasPlaying || screenChanged)
            {
                _wasPlaying = true;
                ResetRateEstimator();
                Volatile.Write(ref _rate, 1.0);
            }

            double rawSongMs = ReadCurrentTimeMs(hProc, gameBase, _offsets);
            if (double.IsFinite(rawSongMs))
            {
                FeedSongTime(rawSongMs, nowHostMs);
            }
        }
        else
        {
            if (_wasPlaying)
            {
                _wasPlaying = false;
                ResetRateEstimator();
                Volatile.Write(ref _rate, 1.0);
            }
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
                double prevSong = _lastRawSongMs;
                _lastRawSongMs = rawSongMs;
                _lastTimeAdvanceHostMs = hostNowMs;

                // Reset rate estimator on seek/retry jumps.
                if (!double.IsNaN(prevSong) && (rawSongMs < prevSong - 15.0 || rawSongMs - prevSong > 250.0))
                    ResetRateEstimator();
                else
                    UpdateRateEstimator(hostNowMs, rawSongMs);
            }
            else if (_timeMoving && hostNowMs - _lastTimeAdvanceHostMs > 65.0)
            {
                // Pause detected: clock stopped advancing for >65 ms.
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

    private void ResetRateEstimator()
    {
        _rateSampleHead = 0;
        _rateSampleCount = 0;
    }

    private void UpdateRateEstimator(double hostMs, double songMs)
    {
        _rateSamples[_rateSampleHead] = (hostMs, songMs);
        _rateSampleHead = (_rateSampleHead + 1) % _rateSamples.Length;
        if (_rateSampleCount < _rateSamples.Length)
            _rateSampleCount++;

        if (_rateSampleCount < 6)
            return;

        int oldestIdx = (_rateSampleHead - _rateSampleCount + _rateSamples.Length) % _rateSamples.Length;
        var oldest = _rateSamples[oldestIdx];
        double dtHost = hostMs - oldest.HostMs;
        double dtSong = songMs - oldest.SongMs;
        if (dtHost < 80.0 || dtSong <= 0.0)
            return;

        double measured = dtSong / dtHost;
        if (!double.IsFinite(measured) || measured < 0.25 || measured > 3.0)
            return;

        // Snap cleanly to standard rates so jitter never causes pitch/timing wobble.
        double snapped;
        if (Math.Abs(measured - 1.0) <= 0.025) snapped = 1.0;
        else if (Math.Abs(measured - 1.5) <= 0.025) snapped = 1.5;
        else if (Math.Abs(measured - 0.75) <= 0.025) snapped = 0.75;
        else
        {
            double cur = Volatile.Read(ref _rate);
            snapped = cur + (measured - cur) * 0.25;
        }

        Volatile.Write(ref _rate, Math.Clamp(snapped, 0.25, 3.0));
    }

    // ==================== Pattern Scanner & OsuGame Resolution ====================

    private static ulong FindGameBaseAddress(
        IntPtr hProc,
        LazerOffsets off,
        out ulong foundVtableVal,
        out ulong foundApiPtr,
        out int totalAnchorMatches)
    {
        foundVtableVal = 0;
        foundApiPtr = 0;
        totalAnchorMatches = 0;

        ulong fallbackMatch = 0;
        ulong fallbackVtableVal = 0;
        ulong fallbackApiPtr = 0;

        ulong address = 0x10000;
        int mbiSize = Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
        byte[] chunk = new byte[ScanChunkSize + 12];

        while (VirtualQueryEx(hProc, (IntPtr)address, out var mbi, (nuint)mbiSize) != 0)
        {
            ulong regionBase = (ulong)mbi.BaseAddress;
            ulong regionSize = (ulong)mbi.RegionSize;
            if (regionSize == 0)
                break;

            bool committed = mbi.State == MemCommit;
            bool readable = (mbi.Protect & PageGuard) == 0 &&
                            (mbi.Protect & PageNoAccess) == 0 &&
                            ((mbi.Protect & 0xFF) == PageReadWrite || (mbi.Protect & 0xFF) == PageExecuteReadWrite);

            if (committed && readable)
            {
                ulong offset = 0;
                while (offset < regionSize)
                {
                    ulong remaining = regionSize - offset;
                    int toRead = (int)Math.Min((ulong)ScanChunkSize, remaining);
                    if (toRead < AnchorPattern.Length)
                        break;

                    // Include small overlap for patterns straddling chunk boundaries.
                    int overlapRead = (int)Math.Min((ulong)(toRead + AnchorPattern.Length - 1), remaining);
                    if (ReadBytes(hProc, regionBase + offset, chunk, overlapRead, out int bytesRead) && bytesRead >= AnchorPattern.Length)
                    {
                        var span = chunk.AsSpan(0, bytesRead);
                        int searchPos = 0;
                        while (searchPos <= bytesRead - AnchorPattern.Length)
                        {
                            int hit = span[searchPos..].IndexOf(AnchorPattern);
                            if (hit < 0)
                                break;

                            totalAnchorMatches++;
                            ulong anchorAddr = regionBase + offset + (ulong)(searchPos + hit);
                            searchPos += hit + 1;

                            if (TryResolveFromAnchor(hProc, anchorAddr, off, out ulong gameBase, out ulong vtableVal, out ulong apiPtr, out bool exactVtable))
                            {
                                if (exactVtable)
                                {
                                    foundVtableVal = vtableVal;
                                    foundApiPtr = apiPtr;
                                    return gameBase;
                                }
                                if (fallbackMatch == 0)
                                {
                                    fallbackMatch = gameBase;
                                    fallbackVtableVal = vtableVal;
                                    fallbackApiPtr = apiPtr;
                                }
                            }
                        }
                    }

                    offset += (ulong)toRead;
                }
            }

            if (regionBase > ulong.MaxValue - regionSize)
                break;
            address = regionBase + regionSize;
            if (address >= 0x7FFFFFFFFFFFUL)
                break;
        }

        if (fallbackMatch != 0)
        {
            foundVtableVal = fallbackVtableVal;
            foundApiPtr = fallbackApiPtr;
            return fallbackMatch;
        }

        return 0;
    }

    private static bool TryResolveFromAnchor(
        IntPtr hProc,
        ulong anchor,
        LazerOffsets off,
        out ulong gameBase,
        out ulong vtableVal,
        out ulong apiPtr,
        out bool exactVtable)
    {
        gameBase = 0;
        vtableVal = 0;
        apiPtr = 0;
        exactVtable = false;

        foreach (int delta in AnchorDeltas)
        {
            if (anchor <= (ulong)delta) continue;
            ulong extLink = ReadUInt64(hProc, anchor - (ulong)delta);
            if (extLink < 0x10000) continue;

            ulong api = ReadUInt64(hProc, extLink + (ulong)off.ExternalLinkOpenerApi);
            if (api < 0x10000) continue;

            ulong gb = ReadUInt64(hProc, api + (ulong)off.ApiAccessGame);
            if (gb < 0x10000) continue;

            ulong vtable = ReadUInt64(hProc, gb);
            if (vtable < 0x10000) continue;

            ulong vtVal = ReadUInt64(hProc, vtable);
            bool isExact = vtVal == off.GameBaseVtable || vtVal == off.FallbackGameBaseVtable;
            bool isConsistent = ReadUInt64(hProc, gb + (ulong)off.GameBaseApi) == api &&
                                ReadUInt64(hProc, gb + (ulong)off.GameScreenStack) >= 0x10000 &&
                                ReadUInt64(hProc, gb + (ulong)off.GameBaseBeatmap) >= 0x10000;

            if (isExact || isConsistent)
            {
                gameBase = gb;
                vtableVal = vtVal;
                apiPtr = api;
                exactVtable = isExact;
                return true;
            }
        }

        return false;
    }

    private static bool ValidateGameBaseFast(IntPtr hProc, ulong gameBase, ulong cachedVtable, ulong cachedApi, LazerOffsets off)
    {
        ulong vtable = ReadUInt64(hProc, gameBase);
        if (vtable < 0x10000) return false;
        ulong vtVal = ReadUInt64(hProc, vtable);
        if (vtVal != cachedVtable && vtVal != off.GameBaseVtable && vtVal != off.FallbackGameBaseVtable)
            return false;
        if (cachedApi >= 0x10000 && ReadUInt64(hProc, gameBase + (ulong)off.GameBaseApi) != cachedApi)
            return false;
        return true;
    }

    // ==================== Field Readers (tosu offsets.json layout) ====================

    private static ulong ReadCurrentScreen(IntPtr hProc, ulong gameBase, LazerOffsets off, out int count)
    {
        count = 0;
        ulong screenStack = ReadUInt64(hProc, gameBase + (ulong)off.GameScreenStack);
        if (screenStack < 0x10000) return 0;

        ulong stackList = ReadUInt64(hProc, screenStack + (ulong)off.ScreenStackStack);
        if (stackList < 0x10000) return 0;

        count = ReadInt32(hProc, stackList + 0x10);
        if (count <= 0 || count > 64) return 0;

        ulong items = ReadUInt64(hProc, stackList + 0x08);
        if (items < 0x10000) return 0;

        return ReadUInt64(hProc, items + 0x10 + (ulong)((count - 1) * 8));
    }

    private static string ClassifyScreen(IntPtr hProc, ulong gameBase, ulong screen, LazerOffsets off, out bool isPlaying)
    {
        isPlaying = false;
        if (screen < 0x10000) return "Menu";

        ulong api = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseApi);
        ulong spectatorClient = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseSpectatorClient);
        ulong scoreManager = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseScoreManager);
        ulong leaderboardManager = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseLeaderboardManager);
        ulong osuLogo = ReadUInt64(hProc, gameBase + (ulong)off.GameOsuLogo);
        ulong realm = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseRealm);
        ulong diffCache = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseDifficultyCache);

        ulong screenLogo = ReadUInt64(hProc, screen + (ulong)off.OsuScreenLogo);

        bool isPlayerLoader =
            osuLogo >= 0x10000 &&
            screenLogo == osuLogo &&
            ReadUInt64(hProc, screen + (ulong)off.PlayerLoaderOsuLogo) == osuLogo &&
            ReadUInt64(hProc, screen + (ulong)off.PlayerLoaderLeaderboardManager) == leaderboardManager;

        if (isPlayerLoader)
            return "PlayerLoader";

        bool isSubmittingPlayer =
            api >= 0x10000 &&
            ReadUInt64(hProc, screen + (ulong)off.SubmittingPlayerApi) == api &&
            ReadUInt64(hProc, screen + (ulong)off.SubmittingPlayerSpectatorClient) == spectatorClient;

        bool isPlayerOrReplay =
            api >= 0x10000 &&
            ReadUInt64(hProc, screen + (ulong)off.PlayerApi) == api &&
            ReadUInt64(hProc, screen + (ulong)off.PlayerScoreManager) == scoreManager;

        if (isSubmittingPlayer || isPlayerOrReplay)
        {
            isPlaying = true;
            return isSubmittingPlayer ? "Play" : "Replay/Play";
        }

        if (ReadUInt64(hProc, screen + (ulong)off.SongSelectGame) == gameBase)
            return "SongSelect";

        bool isResults =
            osuLogo >= 0x10000 &&
            screenLogo == osuLogo &&
            ((api >= 0x10000 && ReadUInt64(hProc, screen + (ulong)off.SoloResultsApi) == api) ||
             (diffCache >= 0x10000 && ReadUInt64(hProc, screen + (ulong)off.SoloResultsV2DiffCache) == diffCache));
        if (isResults)
            return "Results";

        if (realm >= 0x10000 && api >= 0x10000 &&
            ReadUInt64(hProc, screen + (ulong)off.EditorRealm) == realm &&
            ReadUInt64(hProc, screen + (ulong)off.EditorApi) == api)
            return "Editor";

        return "Menu";
    }

    private static double ReadCurrentTimeMs(IntPtr hProc, ulong gameBase, LazerOffsets off)
    {
        ulong beatmapClock = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseBeatmapClock);
        if (beatmapClock < 0x10000) return double.NaN;

        ulong finalClock = ReadUInt64(hProc, beatmapClock + (ulong)off.FramedBeatmapClockFinalClockSource);
        if (finalClock < 0x10000) return double.NaN;

        return ReadDouble(hProc, finalClock + (ulong)off.FramedClockCurrentTime);
    }

    private static string ReadMemoryBasePath(IntPtr hProc, ulong gameBase, LazerOffsets off)
    {
        ulong storage = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseStorage);
        if (storage < 0x10000) return "";

        ulong underlying = ReadUInt64(hProc, storage + (ulong)off.WrappedStorageUnderlyingStorage);
        if (underlying < 0x10000) return "";

        ulong strPtr = ReadUInt64(hProc, underlying + (ulong)off.StorageBasePath);
        return ReadSharpString(hProc, strPtr);
    }

    private static string? TryGetResourcesDllPath(Process proc)
    {
        try
        {
            string? exePath = proc.MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath)) return null;
            string? dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrEmpty(dir)) return null;
            string candidate = Path.Combine(dir, "osu.Game.Resources.dll");
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static ulong PeekActiveSkinPtr(IntPtr hProc, ulong gameBase, LazerOffsets off, out string skinName)
    {
        skinName = "";
        ulong skinMgr = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseSkinManager);
        if (skinMgr < 0x10000) return 0;

        ulong curSkinBind = ReadUInt64(hProc, skinMgr + (ulong)off.SkinManagerCurrentSkin);
        if (curSkinBind < 0x10000) return 0;

        ulong skinPtr = ReadUInt64(hProc, curSkinBind + (ulong)off.BindableRefValue);
        if (skinPtr < 0x10000) return 0;

        skinName = ReadSharpString(hProc, ReadUInt64(hProc, skinPtr + (ulong)off.SkinName));
        return skinPtr;
    }

    private static ActiveSkinInfo? ReadActiveSkin(
        IntPtr hProc,
        ulong gameBase,
        LazerOffsets off,
        string filesRoot,
        string? resourcesDllPath)
    {
        ulong skinPtr = PeekActiveSkinPtr(hProc, gameBase, off, out string skinName);
        if (skinPtr < 0x10000) return null;

        var fileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ulong store = ReadUInt64(hProc, skinPtr + (ulong)off.SkinStore);
        if (store >= 0x10000)
        {
            ulong storesList = ReadUInt64(hProc, store + 16);
            if (storesList >= 0x10000)
            {
                ulong items = ReadUInt64(hProc, storesList + 8);
                int count = ReadInt32(hProc, storesList + 16);
                if (items >= 0x10000 && count > 0 && count <= 16)
                {
                    for (int i = 0; i < count; i++)
                    {
                        ulong child = ReadUInt64(hProc, items + 16 + (ulong)(i * 8));
                        if (child < 0x10000) continue;

                        // RealmBackedResourceStore.fileToStoragePathMapping (Lazy<Dictionary<string, string>>)
                        ulong lazyMap = ReadUInt64(hProc, child + 0x30);
                        if (lazyMap < 0x10000) continue;

                        ulong dict = ReadUInt64(hProc, lazyMap + 0x18);
                        if (dict < 0x10000) continue;

                        ulong entries = ReadUInt64(hProc, dict + 0x10);
                        int entryCount = ReadInt32(hProc, dict + 0x38);
                        if (entries < 0x10000 || entryCount <= 0 || entryCount >= 10000) continue;

                        int arrLen = ReadInt32(hProc, entries + 8);
                        if (arrLen < entryCount || arrLen > 20000) continue;

                        for (int j = 0; j < entryCount; j++)
                        {
                            ulong e = entries + 0x10 + (ulong)(j * 24);
                            string key = ReadSharpString(hProc, ReadUInt64(hProc, e + 0));
                            if (key.Length == 0) continue;

                            string lower = key.Replace('\\', '/').ToLowerInvariant();
                            if (!lower.EndsWith(".wav", StringComparison.Ordinal) &&
                                !lower.EndsWith(".ogg", StringComparison.Ordinal) &&
                                !lower.EndsWith(".mp3", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            string relPath = ReadSharpString(hProc, ReadUInt64(hProc, e + 8));
                            if (relPath.Length == 0) continue;

                            fileMap.TryAdd(lower, relPath);
                            int slash = lower.LastIndexOf('/');
                            if (slash >= 0 && slash + 1 < lower.Length)
                                fileMap.TryAdd(lower[(slash + 1)..], relPath);
                        }
                    }
                }
            }
        }

        return new ActiveSkinInfo(
            string.IsNullOrWhiteSpace(skinName) ? "Unknown Skin" : skinName,
            skinPtr,
            fileMap,
            filesRoot,
            resourcesDllPath);
    }

    private readonly record struct BeatmapMeta(string Hash, string Title, string Artist, string Version);

    private static BeatmapMeta ReadBeatmapMetadata(IntPtr hProc, ulong gameBase, LazerOffsets off)
    {
        ulong bindable = ReadUInt64(hProc, gameBase + (ulong)off.GameBaseBeatmap);
        if (bindable < 0x10000) return new BeatmapMeta("", "", "", "");

        ulong working = ReadUInt64(hProc, bindable + (ulong)off.BindableRefValue);
        if (working < 0x10000) return new BeatmapMeta("", "", "", "");

        ulong bmInfo = ReadUInt64(hProc, working + (ulong)off.WorkingBeatmapInfo);
        if (bmInfo < 0x10000) return new BeatmapMeta("", "", "", "");

        string hash = ReadSharpString(hProc, ReadUInt64(hProc, bmInfo + (ulong)off.BeatmapInfoHash));
        string version = ReadSharpString(hProc, ReadUInt64(hProc, bmInfo + (ulong)off.BeatmapInfoDiffName));

        string title = "";
        string artist = "";
        ulong meta = ReadUInt64(hProc, bmInfo + (ulong)off.BeatmapInfoMetadata);
        if (meta >= 0x10000)
        {
            title = ReadSharpString(hProc, ReadUInt64(hProc, meta + (ulong)off.MetadataTitle));
            artist = ReadSharpString(hProc, ReadUInt64(hProc, meta + (ulong)off.MetadataArtist));
        }

        return new BeatmapMeta(hash, title, artist, version);
    }

    // ==================== P/Invoke Memory Helpers ====================

    private static unsafe bool ReadBytes(IntPtr hProc, ulong address, byte[] buffer, int size, out int bytesRead)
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

    private static unsafe ulong ReadUInt64(IntPtr hProc, ulong address)
    {
        if (address < 0x10000) return 0;
        ulong value = 0;
        return ReadProcessMemory(hProc, (IntPtr)address, &value, 8, out nint read) && read == 8 ? value : 0;
    }

    private static unsafe int ReadInt32(IntPtr hProc, ulong address)
    {
        if (address < 0x10000) return 0;
        int value = 0;
        return ReadProcessMemory(hProc, (IntPtr)address, &value, 4, out nint read) && read == 4 ? value : 0;
    }

    private static unsafe double ReadDouble(IntPtr hProc, ulong address)
    {
        if (address < 0x10000) return double.NaN;
        double value = 0;
        return ReadProcessMemory(hProc, (IntPtr)address, &value, 8, out nint read) && read == 8 ? value : double.NaN;
    }

    private static unsafe string ReadSharpString(IntPtr hProc, ulong strPtr)
    {
        if (strPtr < 0x10000) return "";
        int len = ReadInt32(hProc, strPtr + 8);
        if (len <= 0 || len > 512) return "";
        int byteCount = len * 2;
        byte[] buf = new byte[byteCount];
        fixed (byte* p = buf)
        {
            if (!ReadProcessMemory(hProc, (IntPtr)(strPtr + 12), p, byteCount, out nint read) || read != byteCount)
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

    /// <summary>
    /// Embedded osu!lazer 2026.1223.1 offsets (same schema as tosu offsets.json).
    /// Place an offsets.json next to OsuBeatHitsound.exe to override on future lazer updates.
    /// </summary>
    private sealed class LazerOffsets
    {
        public string OsuVersion { get; set; } = "2026.1223.1";
        public ulong GameBaseVtable { get; set; } = 8074555293696UL;
        public ulong FallbackGameBaseVtable { get; set; } = 7730957910016UL;

        public int GameScreenStack { get; set; } = 1592;
        public int GameOsuLogo { get; set; } = 1632;

        public int GameBaseApi { get; set; } = 1080;
        public int GameBaseSpectatorClient { get; set; } = 1216;
        public int GameBaseScoreManager { get; set; } = 1024;
        public int GameBaseLeaderboardManager { get; set; } = 1184;
        public int GameBaseBeatmapClock { get; set; } = 1256;
        public int GameBaseStorage { get; set; } = 1088;
        public int GameBaseSkinManager { get; set; } = 1040;
        public int GameBaseBeatmap { get; set; } = 1104;
        public int GameBaseRealm { get; set; } = 1240;
        public int GameBaseDifficultyCache { get; set; } = 1136;

        public int SkinManagerCurrentSkin { get; set; } = 88;
        public int SkinStore { get; set; } = 72;
        public int SkinName { get; set; } = 80;

        public int ExternalLinkOpenerApi { get; set; } = 536;
        public int ApiAccessGame { get; set; } = 784;
        public int ScreenStackStack { get; set; } = 800;

        public int BindableRefValue { get; set; } = 0x20;
        public int WorkingBeatmapInfo { get; set; } = 8;
        public int BeatmapInfoDiffName { get; set; } = 24;
        public int BeatmapInfoMetadata { get; set; } = 48;
        public int BeatmapInfoHash { get; set; } = 80;
        public int MetadataTitle { get; set; } = 24;
        public int MetadataArtist { get; set; } = 40;

        public int WrappedStorageUnderlyingStorage { get; set; } = 16;
        public int StorageBasePath { get; set; } = 8;

        public int FramedBeatmapClockFinalClockSource { get; set; } = 536;
        public int FramedClockCurrentTime { get; set; } = 48;

        public int SongSelectGame { get; set; } = 1032;
        public int PlayerApi { get; set; } = 1016;
        public int PlayerScoreManager { get; set; } = 1008;
        public int SubmittingPlayerApi { get; set; } = 1272;
        public int SubmittingPlayerSpectatorClient { get; set; } = 1280;
        public int PlayerLoaderOsuLogo { get; set; } = 1176;
        public int PlayerLoaderLeaderboardManager { get; set; } = 1168;
        public int SoloResultsApi { get; set; } = 1040;
        public int SoloResultsV2DiffCache { get; set; } = 1000;
        public int OsuScreenLogo { get; set; } = 896;
        public int EditorRealm { get; set; } = 960;
        public int EditorApi { get; set; } = 1096;

        public static LazerOffsets LoadOrDefault()
        {
            var o = new LazerOffsets();
            string path = Path.Combine(AppContext.BaseDirectory, "offsets.json");
            if (!File.Exists(path))
                return o;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var r = doc.RootElement;

                if (r.TryGetProperty("OsuVersion", out var v)) o.OsuVersion = v.GetString() ?? o.OsuVersion;
                if (r.TryGetProperty("GameBaseVtable", out var vt) && vt.TryGetUInt64(out ulong vtVal)) o.GameBaseVtable = vtVal;

                ReadInt(r, "osu.Game.OsuGame", "<ScreenStack>k__BackingField", v => o.GameScreenStack = v);
                ReadInt(r, "osu.Game.OsuGame", "osuLogo", v => o.GameOsuLogo = v);

                ReadInt(r, "osu.Game.OsuGameBase", "<API>k__BackingField", v => o.GameBaseApi = v);
                ReadInt(r, "osu.Game.OsuGameBase", "<SpectatorClient>k__BackingField", v => o.GameBaseSpectatorClient = v);
                ReadInt(r, "osu.Game.OsuGameBase", "<ScoreManager>k__BackingField", v => o.GameBaseScoreManager = v);
                ReadInt(r, "osu.Game.OsuGameBase", "<LeaderboardManager>k__BackingField", v => o.GameBaseLeaderboardManager = v);
                ReadInt(r, "osu.Game.OsuGameBase", "beatmapClock", v => o.GameBaseBeatmapClock = v);
                ReadInt(r, "osu.Game.OsuGameBase", "<Storage>k__BackingField", v => o.GameBaseStorage = v);
                ReadInt(r, "osu.Game.OsuGameBase", "<SkinManager>k__BackingField", v => o.GameBaseSkinManager = v);
                ReadInt(r, "osu.Game.OsuGameBase", "<Beatmap>k__BackingField", v => o.GameBaseBeatmap = v);
                ReadInt(r, "osu.Game.Skinning.SkinManager", "CurrentSkin", v => o.SkinManagerCurrentSkin = v);
                ReadInt(r, "osu.Game.Skinning.Skin", "store", v => o.SkinStore = v);
                ReadInt(r, "osu.Game.Skinning.Skin", "<Name>k__BackingField", v => o.SkinName = v);
                ReadInt(r, "osu.Game.OsuGameBase", "realm", v => o.GameBaseRealm = v);
                ReadInt(r, "osu.Game.OsuGameBase", "difficultyCache", v => o.GameBaseDifficultyCache = v);

                ReadInt(r, "osu.Game.Online.Chat.ExternalLinkOpener", "<api>k__BackingField", v => o.ExternalLinkOpenerApi = v);
                ReadInt(r, "osu.Game.Online.API.APIAccess", "game", v => o.ApiAccessGame = v);
                ReadInt(r, "osu.Framework.Screens.ScreenStack", "stack", v => o.ScreenStackStack = v);

                ReadInt(r, "osu.Game.Beatmaps.WorkingBeatmapCache+BeatmapManagerWorkingBeatmap", "BeatmapInfo", v => o.WorkingBeatmapInfo = v);
                ReadInt(r, "osu.Game.Beatmaps.BeatmapInfo", "<DifficultyName>k__BackingField", v => o.BeatmapInfoDiffName = v);
                ReadInt(r, "osu.Game.Beatmaps.BeatmapInfo", "<Metadata>k__BackingField", v => o.BeatmapInfoMetadata = v);
                ReadInt(r, "osu.Game.Beatmaps.BeatmapInfo", "<Hash>k__BackingField", v => o.BeatmapInfoHash = v);
                ReadInt(r, "osu.Game.Beatmaps.BeatmapMetadata", "<Title>k__BackingField", v => o.MetadataTitle = v);
                ReadInt(r, "osu.Game.Beatmaps.BeatmapMetadata", "<Artist>k__BackingField", v => o.MetadataArtist = v);

                ReadInt(r, "osu.Game.IO.WrappedStorage", "<UnderlyingStorage>k__BackingField", v => o.WrappedStorageUnderlyingStorage = v);
                ReadInt(r, "osu.Framework.Platform.Storage", "<BasePath>k__BackingField", v => o.StorageBasePath = v);

                ReadInt(r, "osu.Game.Beatmaps.FramedBeatmapClock", "finalClockSource", v => o.FramedBeatmapClockFinalClockSource = v);
                ReadInt(r, "osu.Framework.Timing.FramedClock", "<CurrentTime>k__BackingField", v => o.FramedClockCurrentTime = v);

                ReadInt(r, "osu.Game.Screens.Select.SongSelect", "<game>k__BackingField", v => o.SongSelectGame = v);
                ReadInt(r, "osu.Game.Screens.Play.Player", "<api>k__BackingField", v => o.PlayerApi = v);
                ReadInt(r, "osu.Game.Screens.Play.Player", "<scoreManager>k__BackingField", v => o.PlayerScoreManager = v);
                ReadInt(r, "osu.Game.Screens.Play.SubmittingPlayer", "<api>k__BackingField", v => o.SubmittingPlayerApi = v);
                ReadInt(r, "osu.Game.Screens.Play.SubmittingPlayer", "<spectatorClient>k__BackingField", v => o.SubmittingPlayerSpectatorClient = v);
                ReadInt(r, "osu.Game.Screens.Play.PlayerLoader", "osuLogo", v => o.PlayerLoaderOsuLogo = v);
                ReadInt(r, "osu.Game.Screens.Play.PlayerLoader", "<leaderboardManager>k__BackingField", v => o.PlayerLoaderLeaderboardManager = v);
                ReadInt(r, "osu.Game.Screens.Ranking.SoloResultsScreen", "<api>k__BackingField", v => o.SoloResultsApi = v);
                ReadInt(r, "osu.Game.Screens.RankingV2.SoloResultsScreenV2", "<difficultyCache>k__BackingField", v => o.SoloResultsV2DiffCache = v);
                ReadInt(r, "osu.Game.Screens.OsuScreen", "<logo>k__BackingField", v => o.OsuScreenLogo = v);
                ReadInt(r, "osu.Game.Screens.Edit.Editor", "<realm>k__BackingField", v => o.EditorRealm = v);
                ReadInt(r, "osu.Game.Screens.Edit.Editor", "<api>k__BackingField", v => o.EditorApi = v);
            }
            catch
            {
                // Ignore malformed overrides and fall back to embedded defaults.
            }

            return o;
        }

        private static void ReadInt(JsonElement root, string section, string field, Action<int> apply)
        {
            if (root.TryGetProperty(section, out var sec) && sec.ValueKind == JsonValueKind.Object &&
                sec.TryGetProperty(field, out var prop) && prop.TryGetInt32(out int val))
            {
                apply(val);
            }
        }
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
