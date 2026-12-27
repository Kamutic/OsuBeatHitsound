using System.Drawing.Drawing2D;
using OsuBeatHitsound.Audio;
using OsuBeatHitsound.Models;
using OsuBeatHitsound.Sync;

namespace OsuBeatHitsound.UI;

public sealed class MainForm : Form
{
    private static readonly Color BgColor = Color.FromArgb(20, 22, 29);
    private static readonly Color CardColor = Color.FromArgb(30, 34, 45);
    private static readonly Color BorderColor = Color.FromArgb(46, 53, 69);
    private static readonly Color ControlBg = Color.FromArgb(39, 44, 58);
    private static readonly Color AccentColor = Color.FromArgb(255, 102, 170);
    private static readonly Color GoodColor = Color.FromArgb(56, 211, 159);
    private static readonly Color WarnColor = Color.FromArgb(245, 183, 79);
    private static readonly Color TextPrimary = Color.FromArgb(242, 244, 248);
    private static readonly Color TextSecondary = Color.FromArgb(154, 163, 181);

    private readonly AppSettings _settings;
    private AppSettings _audioSettings;
    private IOsuSyncSource _sync;
    private readonly BeatAudioEngine _audio;
    private readonly System.Windows.Forms.Timer _uiTimer;

    // Header controls
    private readonly Label _statusPill;
    private readonly Label _wasapiLabel;
    private readonly Button _lazerToggleBtn;
    private readonly Button _stableToggleBtn;
    private readonly Button _enableButton;
    private readonly Panel _beatLed;

    // Now Playing controls
    private readonly Label _mapTitleLabel;
    private readonly Label _modeBadge;
    private readonly Label _rateBadge;
    private readonly Label _timeLabel;
    private readonly Label _eventsLabel;
    private readonly Button _localTestButton;

    // Offset & calibration controls
    private readonly Label _offsetValueLabel;
    private readonly TrackBar _offsetTrackBar;
    private readonly Button _metroButton;
    private readonly Button _tapButton;
    private readonly Label _tapDeltaLabel;
    private readonly Button _applyDeltaButton;
    private readonly Queue<double> _tapDeltas = new();
    private double _measuredAvgDeltaMs;
    private bool _hasMeasuredDelta;

    // Sound kit controls
    private readonly Label _volValueLabel;
    private readonly TrackBar _volTrackBar;
    private readonly ComboBox _kitCombo;
    private readonly Button _browseWavButton;
    private readonly Label _wavFolderLabel;
    private readonly CheckBox _uniformTickCheck;

    // Mode option checkboxes
    private readonly CheckBox _repeatsCheck;
    private readonly CheckBox _tailsCheck;
    private readonly CheckBox _ticksCheck;
    private readonly CheckBox _lnReleaseCheck;

    // Footer status
    private readonly Button _setFilesBtn;
    private readonly Label _footerHintLabel;
    private bool _updatingUi;
    private double _lastSeenTriggerHostMs;
    private int _ledBrightness;

    public MainForm()
    {
        _settings = AppSettings.Load();
        _audioSettings = _settings.Clone();

        _sync = CreateSyncSource(_settings);
        _audio = new BeatAudioEngine(
            () => Volatile.Read(ref _sync).CurrentSnapshot,
            () => Volatile.Read(ref _sync).CurrentMap,
            () => Volatile.Read(ref _audioSettings));

        _sync.SkinChanged += OnActiveSkinChanged;
        if (_sync.CurrentSkin is { } initialSkin)
            _audio.RequestActiveSkinReload(initialSkin);

        Text = "OsuBeatHitsound";
        try
        {
            var exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (exeIcon is not null)
                Icon = exeIcon;
        }
        catch
        {
            // Keep default icon if extraction fails.
        }
        ClientSize = new Size(520, 648);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = BgColor;
        ForeColor = TextPrimary;
        Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);
        DoubleBuffered = true;
        KeyPreview = true;

        int pad = 16;
        int cardW = ClientSize.Width - pad * 2;
        int y = 14;

        // ===== HEADER =====
        var titleLabel = new Label
        {
            Text = "OsuBeatHitsound",
            Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(pad, y)
        };
        Controls.Add(titleLabel);

        _beatLed = new Panel
        {
            Size = new Size(12, 12),
            Location = new Point(pad + 178, y + 9),
            BackColor = BorderColor
        };
        _beatLed.Paint += BeatLed_Paint;
        Controls.Add(_beatLed);

        _lazerToggleBtn = CreateButton("lazer", 56, 30, ControlBg);
        _lazerToggleBtn.Font = new Font("Segoe UI", 8.25f, FontStyle.Bold);
        _lazerToggleBtn.Location = new Point(ClientSize.Width - pad - 92 - 8 - 58 - 56, y + 1);
        _lazerToggleBtn.Click += (_, _) => SwitchClientTarget(AppSettings.ClientLazer);
        Controls.Add(_lazerToggleBtn);

        _stableToggleBtn = CreateButton("stable", 58, 30, ControlBg);
        _stableToggleBtn.Font = new Font("Segoe UI", 8.25f, FontStyle.Bold);
        _stableToggleBtn.Location = new Point(ClientSize.Width - pad - 92 - 8 - 58, y + 1);
        _stableToggleBtn.Click += (_, _) => SwitchClientTarget(AppSettings.ClientStable);
        Controls.Add(_stableToggleBtn);
        RefreshClientToggleButtons();

        _enableButton = CreateButton(_settings.Enabled ? "ACTIVE" : "MUTED", 92, 30, _settings.Enabled ? AccentColor : ControlBg);
        _enableButton.Font = new Font("Segoe UI", 8.75f, FontStyle.Bold);
        _enableButton.Location = new Point(ClientSize.Width - pad - 92, y + 1);
        _enableButton.Click += (_, _) =>
        {
            _settings.Enabled = !_settings.Enabled;
            PushSettingsAndSave();
            RefreshEnableButton();
        };
        Controls.Add(_enableButton);

        y += 30;
        _statusPill = new Label
        {
            Text = "● Waiting for osu!lazer...",
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            ForeColor = WarnColor,
            AutoSize = true,
            Location = new Point(pad, y)
        };
        Controls.Add(_statusPill);

        _wasapiLabel = new Label
        {
            Text = "WASAPI initializing...",
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = TextSecondary,
            AutoSize = false,
            Size = new Size(250, 18),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(ClientSize.Width - pad - 250, y)
        };
        Controls.Add(_wasapiLabel);

        y += 28;

        // ===== NOW PLAYING CARD =====
        var npCard = CreateCard(pad, y, cardW, 108);
        Controls.Add(npCard);

        npCard.Controls.Add(CreateSectionHeader("NOW PLAYING", 14, 10));

        _localTestButton = CreateButton("Load .osu Test", 112, 26, ControlBg);
        _localTestButton.Location = new Point(cardW - 126, 7);
        _localTestButton.Click += LocalTestButton_Click;
        npCard.Controls.Add(_localTestButton);

        _mapTitleLabel = new Label
        {
            Text = "No beatmap loaded",
            Font = new Font("Segoe UI", 10.25f, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoEllipsis = true,
            Location = new Point(14, 34),
            Size = new Size(cardW - 28, 22)
        };
        npCard.Controls.Add(_mapTitleLabel);

        _modeBadge = CreateBadge("mode: —", 14, 66, 98);
        _rateBadge = CreateBadge("1.00×", 118, 66, 62);
        npCard.Controls.Add(_modeBadge);
        npCard.Controls.Add(_rateBadge);

        _timeLabel = new Label
        {
            Text = "00:00.0",
            Font = new Font("Consolas", 11f, FontStyle.Bold),
            ForeColor = AccentColor,
            Size = new Size(100, 24),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(cardW - 114, 64)
        };
        npCard.Controls.Add(_timeLabel);

        _eventsLabel = new Label
        {
            Text = "0 events",
            Font = new Font("Segoe UI", 8.25f),
            ForeColor = TextSecondary,
            Size = new Size(120, 20),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(cardW - 242, 66)
        };
        npCard.Controls.Add(_eventsLabel);

        y += npCard.Height + 12;

        // ===== READ-AHEAD & CALIBRATION CARD =====
        var calCard = CreateCard(pad, y, cardW, 184);
        Controls.Add(calCard);

        calCard.Controls.Add(CreateSectionHeader("READ-AHEAD OFFSET / CALIBRATION", 14, 10));

        _offsetValueLabel = new Label
        {
            Text = FormatOffset(_settings.ReadAheadMs),
            Font = new Font("Consolas", 16f, FontStyle.Bold),
            ForeColor = AccentColor,
            Size = new Size(150, 28),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(cardW - 164, 6)
        };
        calCard.Controls.Add(_offsetValueLabel);

        _offsetTrackBar = new TrackBar
        {
            Minimum = -150,
            Maximum = 150,
            TickFrequency = 25,
            SmallChange = 1,
            LargeChange = 5,
            Value = (int)Math.Round(Math.Clamp(_settings.ReadAheadMs, -150.0, 150.0)),
            Location = new Point(10, 36),
            Size = new Size(cardW - 20, 36),
            BackColor = CardColor
        };
        _offsetTrackBar.ValueChanged += (_, _) =>
        {
            if (_updatingUi) return;
            SetOffset(_offsetTrackBar.Value);
        };
        calCard.Controls.Add(_offsetTrackBar);

        var laterHint = new Label
        {
            Text = "← Later (delay)",
            Font = new Font("Segoe UI", 7.75f),
            ForeColor = TextSecondary,
            AutoSize = true,
            Location = new Point(14, 72)
        };
        var earlierHint = new Label
        {
            Text = "Earlier (read-ahead) →",
            Font = new Font("Segoe UI", 7.75f),
            ForeColor = TextSecondary,
            Size = new Size(150, 16),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(cardW - 164, 72)
        };
        calCard.Controls.Add(laterHint);
        calCard.Controls.Add(earlierHint);

        // Quick nudge buttons
        (string label, double delta)[] nudges =
        [
            ("-10", -10), ("-5", -5), ("-1", -1), ("0", 0), ("+1", 1), ("+5", 5), ("+10", 10)
        ];
        int btnX = 14;
        int btnW = (cardW - 28 - 6 * 6) / 7;
        foreach (var (text, delta) in nudges)
        {
            var b = CreateButton(text == "0" ? "Reset" : text, btnW, 26, ControlBg);
            b.Location = new Point(btnX, 94);
            double d = delta;
            if (text == "0")
                b.Click += (_, _) => SetOffset(0.0);
            else
                b.Click += (_, _) => SetOffset(_settings.ReadAheadMs + d);
            calCard.Controls.Add(b);
            btnX += btnW + 6;
        }

        // Divider
        var divider = new Panel
        {
            BackColor = BorderColor,
            Location = new Point(14, 130),
            Size = new Size(cardW - 28, 1)
        };
        calCard.Controls.Add(divider);

        _metroButton = CreateButton("Start 120 BPM", 112, 32, ControlBg);
        _metroButton.Location = new Point(14, 141);
        _metroButton.Click += MetroButton_Click;
        calCard.Controls.Add(_metroButton);

        _tapButton = CreateButton("Tap on Beat (Space)", 142, 32, ControlBg);
        _tapButton.Location = new Point(132, 141);
        _tapButton.Enabled = false;
        _tapButton.Click += (_, _) => RecordCalibrationTap();
        calCard.Controls.Add(_tapButton);

        _tapDeltaLabel = new Label
        {
            Text = "Avg delta: —",
            Font = new Font("Consolas", 8.75f),
            ForeColor = TextSecondary,
            Size = new Size(120, 32),
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(280, 141)
        };
        calCard.Controls.Add(_tapDeltaLabel);

        _applyDeltaButton = CreateButton("Apply", 68, 32, AccentColor);
        _applyDeltaButton.Location = new Point(cardW - 82, 141);
        _applyDeltaButton.Enabled = false;
        _applyDeltaButton.Click += (_, _) =>
        {
            if (!_hasMeasuredDelta) return;
            // Positive tap delta means user heard/tapped after the audio frame -> increase read-ahead slightly.
            SetOffset(Math.Round(_settings.ReadAheadMs + _measuredAvgDeltaMs, 1));
            _tapDeltas.Clear();
            _hasMeasuredDelta = false;
            _applyDeltaButton.Enabled = false;
            _tapDeltaLabel.Text = "Applied ✓";
            _tapDeltaLabel.ForeColor = GoodColor;
        };
        calCard.Controls.Add(_applyDeltaButton);

        y += calCard.Height + 12;

        // ===== SOUND KIT & VOLUME CARD =====
        var soundCard = CreateCard(pad, y, cardW, 134);
        Controls.Add(soundCard);

        soundCard.Controls.Add(CreateSectionHeader("SOUND KIT & VOLUME", 14, 10));

        _volValueLabel = new Label
        {
            Text = $"{Math.Round(_settings.MasterVolume * 100)}%",
            Font = new Font("Consolas", 9.5f, FontStyle.Bold),
            ForeColor = TextPrimary,
            Size = new Size(52, 18),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(cardW - 66, 9)
        };
        soundCard.Controls.Add(_volValueLabel);

        _volTrackBar = new TrackBar
        {
            Minimum = 0,
            Maximum = 100,
            TickFrequency = 10,
            Value = (int)Math.Round(_settings.MasterVolume * 100f),
            Location = new Point(10, 29),
            Size = new Size(cardW - 20, 32),
            BackColor = CardColor
        };
        _volTrackBar.ValueChanged += (_, _) =>
        {
            if (_updatingUi) return;
            _settings.MasterVolume = _volTrackBar.Value / 100f;
            _volValueLabel.Text = $"{_volTrackBar.Value}%";
            PushSettingsAndSave();
        };
        soundCard.Controls.Add(_volTrackBar);

        _kitCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = ControlBg,
            ForeColor = TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Location = new Point(14, 68),
            Size = new Size(168, 28)
        };
        _kitCombo.Items.AddRange(AppSettings.AvailableKits);
        _kitCombo.SelectedItem = _settings.SoundKit;
        _kitCombo.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingUi) return;
            _settings.SoundKit = _kitCombo.SelectedItem?.ToString() ?? AppSettings.KitActiveSkin;
            _audio.RequestSoundKitReload(_settings.SoundKit, _settings.CustomWavFolder, Volatile.Read(ref _sync).CurrentSkin);
            UpdateWavFolderUi();
            PushSettingsAndSave();
        };
        soundCard.Controls.Add(_kitCombo);

        _browseWavButton = CreateButton("Browse WAV...", 104, 27, ControlBg);
        _browseWavButton.Location = new Point(190, 68);
        _browseWavButton.Click += BrowseWavButton_Click;
        soundCard.Controls.Add(_browseWavButton);

        var testHitButton = CreateButton("Test Hit", 88, 27, ControlBg);
        testHitButton.Location = new Point(cardW - 102, 68);
        testHitButton.Click += (_, _) => _audio.TriggerPreview(HitSoundMask.Normal);
        soundCard.Controls.Add(testHitButton);

        _uniformTickCheck = CreateCheckBox("Uniform Hitsound (primary sound)", _settings.UniformTickMode, 14, 102, 232);
        _uniformTickCheck.CheckedChanged += (_, _) =>
        {
            _settings.UniformTickMode = _uniformTickCheck.Checked;
            PushSettingsAndSave();
        };
        soundCard.Controls.Add(_uniformTickCheck);

        _wavFolderLabel = new Label
        {
            Text = "",
            Font = new Font("Segoe UI", 7.75f),
            ForeColor = TextSecondary,
            AutoEllipsis = true,
            Size = new Size(236, 18),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(cardW - 250, 103)
        };
        soundCard.Controls.Add(_wavFolderLabel);
        UpdateWavFolderUi();

        y += soundCard.Height + 12;

        // ===== MODE OPTIONS CARD =====
        var modeCard = CreateCard(pad, y, cardW, 74);
        Controls.Add(modeCard);

        modeCard.Controls.Add(CreateSectionHeader("STANDARD & MANIA OPTIONS", 14, 10));

        _repeatsCheck = CreateCheckBox("Slider Repeats", _settings.PlaySliderRepeats, 14, 38, 120);
        _tailsCheck = CreateCheckBox("Slider Tails", _settings.PlaySliderTails, 142, 38, 108);
        _ticksCheck = CreateCheckBox("Slider Ticks", _settings.PlaySliderTicks, 256, 38, 106);
        _lnReleaseCheck = CreateCheckBox("LN Releases", _settings.PlayManiaLnReleases, 368, 38, 108);

        _repeatsCheck.CheckedChanged += (_, _) => { _settings.PlaySliderRepeats = _repeatsCheck.Checked; PushSettingsAndSave(); };
        _tailsCheck.CheckedChanged += (_, _) => { _settings.PlaySliderTails = _tailsCheck.Checked; PushSettingsAndSave(); };
        _ticksCheck.CheckedChanged += (_, _) => { _settings.PlaySliderTicks = _ticksCheck.Checked; PushSettingsAndSave(); };
        _lnReleaseCheck.CheckedChanged += (_, _) => { _settings.PlayManiaLnReleases = _lnReleaseCheck.Checked; PushSettingsAndSave(); };

        modeCard.Controls.Add(_repeatsCheck);
        modeCard.Controls.Add(_tailsCheck);
        modeCard.Controls.Add(_ticksCheck);
        modeCard.Controls.Add(_lnReleaseCheck);

        y += modeCard.Height + 12;

        // ===== FOOTER =====
        _setFilesBtn = CreateButton(GetStorageButtonLabel(), 156, 30, ControlBg);
        _setFilesBtn.Location = new Point(pad, y);
        _setFilesBtn.Click += SetFilesFolderBtn_Click;
        Controls.Add(_setFilesBtn);

        _footerHintLabel = new Label
        {
            Text = "Native reader (no tosu) · Set osu! Effect Volume = 0%",
            Font = new Font("Segoe UI", 8.0f),
            ForeColor = TextSecondary,
            Size = new Size(cardW - 166, 30),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(pad + 166, y)
        };
        Controls.Add(_footerHintLabel);

        KeyDown += MainForm_KeyDown;
        FormClosed += (_, _) =>
        {
            _uiTimer?.Stop();
            _audio.Dispose();
            var sync = Volatile.Read(ref _sync);
            sync.SkinChanged -= OnActiveSkinChanged;
            sync.Dispose();
            _settings.Save();
        };

        _uiTimer = new System.Windows.Forms.Timer { Interval = 40 };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();
    }

    private void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space && _audio.IsMetronomeActive)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            RecordCalibrationTap();
        }
    }

    private void SetOffset(double value)
    {
        double clamped = Math.Round(Math.Clamp(value, -150.0, 150.0), 1);
        _settings.ReadAheadMs = clamped;
        _offsetValueLabel.Text = FormatOffset(clamped);
        _updatingUi = true;
        _offsetTrackBar.Value = (int)Math.Round(clamped);
        _updatingUi = false;
        PushSettingsAndSave();
    }

    private void PushSettingsAndSave()
    {
        Volatile.Write(ref _audioSettings, _settings.Clone());
        _settings.Save();
    }

    private void RefreshEnableButton()
    {
        _enableButton.Text = _settings.Enabled ? "ACTIVE" : "MUTED";
        _enableButton.BackColor = _settings.Enabled ? AccentColor : ControlBg;
        _enableButton.ForeColor = _settings.Enabled ? Color.FromArgb(20, 16, 22) : TextSecondary;
    }

    private void UpdateWavFolderUi()
    {
        bool isCustom = _settings.SoundKit == AppSettings.KitCustomWav;
        bool isActiveSkin = _settings.SoundKit == AppSettings.KitActiveSkin;
        _browseWavButton.Enabled = isCustom;
        if (isActiveSkin)
            _wavFolderLabel.Text = _audio.LoadedSoundSummary;
        else if (isCustom && !string.IsNullOrWhiteSpace(_settings.CustomWavFolder))
            _wavFolderLabel.Text = Path.GetFileName(_settings.CustomWavFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        else if (isCustom)
            _wavFolderLabel.Text = "No folder selected";
        else
            _wavFolderLabel.Text = "";
    }

    private void BrowseWavButton_Click(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Select folder containing osu! hitsound WAV files (normal-hitnormal.wav, etc.)",
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(_settings.CustomWavFolder))
            dlg.SelectedPath = _settings.CustomWavFolder;

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _settings.CustomWavFolder = dlg.SelectedPath;
            _settings.SoundKit = AppSettings.KitCustomWav;
            _updatingUi = true;
            _kitCombo.SelectedItem = AppSettings.KitCustomWav;
            _updatingUi = false;
            _audio.RequestSoundKitReload(_settings.SoundKit, _settings.CustomWavFolder);
            UpdateWavFolderUi();
            PushSettingsAndSave();
        }
    }

    private static IOsuSyncSource CreateSyncSource(AppSettings settings) =>
        settings.ClientTarget == AppSettings.ClientStable
            ? new StableMemoryReader(settings.OsuStableSongsFolderOverride)
            : new LazerMemoryReader(settings.OsuFilesFolderOverride);

    private void OnActiveSkinChanged(ActiveSkinInfo skin) =>
        _audio.RequestActiveSkinReload(skin);

    private void SwitchClientTarget(string target)
    {
        if (_settings.ClientTarget == target)
            return;

        _settings.ClientTarget = target;
        PushSettingsAndSave();

        var oldSync = Volatile.Read(ref _sync);
        oldSync.SkinChanged -= OnActiveSkinChanged;

        var newSync = CreateSyncSource(_settings);
        newSync.SkinChanged += OnActiveSkinChanged;
        Volatile.Write(ref _sync, newSync);

        oldSync.Dispose();

        _setFilesBtn.Text = GetStorageButtonLabel();
        RefreshClientToggleButtons();
        if (newSync.CurrentSkin is { } skin)
            _audio.RequestActiveSkinReload(skin);
    }

    private string GetStorageButtonLabel() =>
        _settings.ClientTarget == AppSettings.ClientStable
            ? "Set Songs folder..."
            : "Set osu! files folder...";

    private void RefreshClientToggleButtons()
    {
        bool isLazer = _settings.ClientTarget != AppSettings.ClientStable;
        _lazerToggleBtn.BackColor = isLazer ? AccentColor : ControlBg;
        _lazerToggleBtn.ForeColor = isLazer ? Color.FromArgb(20, 16, 22) : TextSecondary;
        _lazerToggleBtn.FlatAppearance.BorderColor = isLazer ? AccentColor : BorderColor;

        _stableToggleBtn.BackColor = !isLazer ? AccentColor : ControlBg;
        _stableToggleBtn.ForeColor = !isLazer ? Color.FromArgb(20, 16, 22) : TextSecondary;
        _stableToggleBtn.FlatAppearance.BorderColor = !isLazer ? AccentColor : BorderColor;
    }

    private void LocalTestButton_Click(object? sender, EventArgs e)
    {
        var sync = Volatile.Read(ref _sync);
        if (sync.IsLocalTestPlaying)
        {
            sync.StopLocalTest();
            _localTestButton.Text = "Load .osu Test";
            return;
        }

        using var dlg = new OpenFileDialog
        {
            Title = "Select an .osu beatmap file to preview",
            Filter = "osu! beatmaps (*.osu)|*.osu|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            try
            {
                sync.StartLocalTest(dlg.FileName);
                _localTestButton.Text = "Stop Test";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to load beatmap:\n{ex.Message}", "Load Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    private void MetroButton_Click(object? sender, EventArgs e)
    {
        bool start = !_audio.IsMetronomeActive;
        _audio.SetMetronomeActive(start);
        _metroButton.Text = start ? "Stop Metronome" : "Start 120 BPM";
        _metroButton.BackColor = start ? AccentColor : ControlBg;
        _metroButton.ForeColor = start ? Color.FromArgb(20, 16, 22) : TextPrimary;
        _tapButton.Enabled = start;
        if (start)
        {
            _tapDeltas.Clear();
            _hasMeasuredDelta = false;
            _applyDeltaButton.Enabled = false;
            _tapDeltaLabel.Text = "Tap on beat!";
            _tapDeltaLabel.ForeColor = TextSecondary;
        }
    }

    private void RecordCalibrationTap()
    {
        if (!_audio.IsMetronomeActive) return;

        double nowMs = BeatAudioEngine.HostNowMs();
        double lastBeatMs = _audio.LastMetronomeBeatHostMs;
        if (lastBeatMs <= 0.0) return;

        // Compute signed delta to nearest 500 ms (120 BPM) beat grid line.
        double rawDelta = nowMs - lastBeatMs;
        while (rawDelta > 250.0) rawDelta -= 500.0;
        while (rawDelta < -250.0) rawDelta += 500.0;

        _tapDeltas.Enqueue(rawDelta);
        while (_tapDeltas.Count > 8)
            _tapDeltas.Dequeue();

        _measuredAvgDeltaMs = _tapDeltas.Average();
        _hasMeasuredDelta = true;
        _tapDeltaLabel.Text = $"Avg: {(_measuredAvgDeltaMs >= 0 ? "+" : "")}{_measuredAvgDeltaMs:0.0} ms ({_tapDeltas.Count})";
        _tapDeltaLabel.ForeColor = TextPrimary;
        _applyDeltaButton.Enabled = true;
    }

    private void SetFilesFolderBtn_Click(object? sender, EventArgs e)
    {
        var sync = Volatile.Read(ref _sync);
        bool isStable = _settings.ClientTarget == AppSettings.ClientStable;
        using var dlg = new FolderBrowserDialog
        {
            Description = isStable
                ? "Select your osu!stable Songs folder"
                : "Select your osu!lazer storage folder (or its 'files' subfolder)",
            UseDescriptionForTitle = true
        };
        string current = sync.ResolvedStorageRoot;
        if (Directory.Exists(current))
            dlg.SelectedPath = current;

        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            if (isStable)
                _settings.OsuStableSongsFolderOverride = dlg.SelectedPath;
            else
                _settings.OsuFilesFolderOverride = dlg.SelectedPath;
            sync.UpdateStorageOverride(dlg.SelectedPath);
            PushSettingsAndSave();
            _footerHintLabel.Text = $"Folder set: {Path.GetFileName(dlg.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}";
            _footerHintLabel.ForeColor = GoodColor;
        }
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        var sync = Volatile.Read(ref _sync);
        string clientName = _settings.ClientTarget;

        // Connection pill
        if (sync.IsLocalTestPlaying)
        {
            _statusPill.Text = "● Local .osu test playing";
            _statusPill.ForeColor = AccentColor;
            _localTestButton.Text = "Stop Test";
        }
        else if (sync.IsConnected)
        {
            string screen = sync.ActiveScreenName;
            _statusPill.Text = string.IsNullOrEmpty(screen) || screen == "—"
                ? $"● {clientName} latched (native)"
                : $"● {clientName} latched · {screen}";
            _statusPill.ForeColor = GoodColor;
            _localTestButton.Text = "Load .osu Test";
        }
        else
        {
            _statusPill.Text = $"● {sync.StatusNote}";
            _statusPill.ForeColor = WarnColor;
            _localTestButton.Text = "Load .osu Test";
        }

        // WASAPI badge
        if (_audio.IsAudioRunning)
        {
            _wasapiLabel.Text = $"WASAPI {_audio.SampleRate} Hz | ~{_audio.BufferLatencyMs:0.0} ms";
            _wasapiLabel.ForeColor = TextSecondary;
        }
        else if (!string.IsNullOrEmpty(_audio.AudioError))
        {
            _wasapiLabel.Text = "Audio error: " + _audio.AudioError;
            _wasapiLabel.ForeColor = WarnColor;
        }

        // Beatmap info
        var map = sync.CurrentMap;
        var snap = sync.CurrentSnapshot;

        _mapTitleLabel.Text = sync.RemoteMapSummary;
        _modeBadge.Text = map is not null ? map.ModeName : "mode: —";
        _rateBadge.Text = $"{sync.CurrentRate:0.00}×";
        _eventsLabel.Text = map is not null ? $"{map.Events.Length:N0} events" : "0 events";

        double songMs = snap.IsPlaying ? snap.PredictSongMs(BeatAudioEngine.HostNowMs()) : snap.AnchorSongMs;
        if (songMs < 0) songMs = 0;
        var ts = TimeSpan.FromMilliseconds(songMs);
        _timeLabel.Text = $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";

        if (_settings.SoundKit == AppSettings.KitActiveSkin)
            _wavFolderLabel.Text = _audio.LoadedSoundSummary;

        // Beat LED flash
        double trig = _audio.LastTriggerHostMs;
        if (trig > _lastSeenTriggerHostMs)
        {
            _lastSeenTriggerHostMs = trig;
            _ledBrightness = 255;
        }
        else if (_ledBrightness > 0)
        {
            _ledBrightness = Math.Max(0, _ledBrightness - 55);
        }
        _beatLed.Invalidate();
    }

    private void BeatLed_Paint(object? sender, PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        int r = BorderColor.R + ((AccentColor.R - BorderColor.R) * _ledBrightness / 255);
        int g = BorderColor.G + ((AccentColor.G - BorderColor.G) * _ledBrightness / 255);
        int b = BorderColor.B + ((AccentColor.B - BorderColor.B) * _ledBrightness / 255);
        using var brush = new SolidBrush(Color.FromArgb(r, g, b));
        e.Graphics.FillEllipse(brush, 0, 0, _beatLed.Width - 1, _beatLed.Height - 1);
    }

    private static string FormatOffset(double ms) =>
        ms >= 0 ? $"+{ms:0.0} ms" : $"{ms:0.0} ms";

    private static Panel CreateCard(int x, int y, int w, int h)
    {
        var p = new Panel
        {
            Location = new Point(x, y),
            Size = new Size(w, h),
            BackColor = CardColor
        };
        p.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderColor, 1);
            e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
        };
        return p;
    }

    private static Label CreateSectionHeader(string text, int x, int y) => new()
    {
        Text = text,
        Font = new Font("Segoe UI", 7.75f, FontStyle.Bold),
        ForeColor = TextSecondary,
        AutoSize = true,
        Location = new Point(x, y)
    };

    private static Label CreateBadge(string text, int x, int y, int w) => new()
    {
        Text = text,
        Font = new Font("Segoe UI", 8.25f, FontStyle.Bold),
        ForeColor = TextPrimary,
        BackColor = ControlBg,
        TextAlign = ContentAlignment.MiddleCenter,
        Location = new Point(x, y),
        Size = new Size(w, 22)
    };

    private static Button CreateButton(string text, int w, int h, Color bg)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(w, h),
            BackColor = bg,
            ForeColor = bg == AccentColor ? Color.FromArgb(20, 16, 22) : TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = bg == AccentColor ? AccentColor : BorderColor;
        btn.FlatAppearance.BorderSize = 1;
        return btn;
    }

    private static CheckBox CreateCheckBox(string text, bool isChecked, int x, int y, int w) => new()
    {
        Text = text,
        Checked = isChecked,
        ForeColor = TextPrimary,
        BackColor = CardColor,
        Location = new Point(x, y),
        Size = new Size(w, 24),
        Font = new Font("Segoe UI", 8.5f)
    };
}
