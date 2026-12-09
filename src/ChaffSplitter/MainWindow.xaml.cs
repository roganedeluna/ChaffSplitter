using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ChaffSplitter.Audio;
using ChaffSplitter.Helpers;
using ChaffSplitter.Interop;
using ChaffSplitter.Models;
using ChaffSplitter.Services;
using ChaffSplitter.Transcription;
using ChaffSplitter.Views;

namespace ChaffSplitter;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush VuSpeechBrush = CreateFrozenBrush(255, 146, 43);
    private static readonly SolidColorBrush VuIdleBrush = CreateFrozenBrush(32, 201, 151);
    private static readonly SolidColorBrush LockedHudBrush = CreateFrozenBrush(32, 201, 151);
    private static readonly SolidColorBrush UnlockedHudBrush = CreateFrozenBrush(34, 184, 207);
    private static readonly SolidColorBrush ConnectedBrush = CreateFrozenBrush(105, 219, 124);
    private static readonly SolidColorBrush StandbyBrush = CreateFrozenBrush(255, 212, 59);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly SettingsService _settingsService = new();
    private readonly AudioSessionPanService _panService = new();
    private readonly SquadRosterService _squadRoster = new();
    private readonly DiscordIpcSpeakerService _discordIpc = new();
    private readonly SrsTelemetryService _srsTelemetry = new();
    private readonly XeneonBridgeService _xeneonBridge;
    private readonly WhisperService _whisperService;
    private readonly GlobalHotkeyManager _hotkeyManager = new();

    private readonly AudioPipelineChannel _primaryPipeline;
    private readonly AudioPipelineChannel _secondaryPipeline;
    private readonly ObservableCollection<SquadMember> _rosterMembers = new();

    private OverlayWindow? _overlayWindow;
    private OverlayWindow? _secondaryOverlayWindow;
    private DispatcherTimer? _watchdogTimer;
    private bool _watchdogRunning;
    private volatile int _lastPrimarySpeech = -1;
    private volatile bool _isMainUiVisible = true;

    private List<AudioTargetInfo> _discoveredTargets = new();
    private bool _isLoadingUi;
    private int _simIndex;

    private static readonly (CommChannelKind Kind, string Source, int RadioIdx, string Speaker, string Color, string Text)[] SampleComms =
    {
        (CommChannelKind.PrimarySrs, "SRS·R1 251.0", 1, "Spearhead-1", "#66D9E8", "Command, visual on hostile Polaris bearing 045 near OM-2, shields at eighty percent."),
        (CommChannelKind.PrimarySrs, "SRS·R1 251.0", 1, "Cmdr Viper", "#FFD43B", "Break break! Torpedo launch detected from eclipse wing, pop chaff and flare, burn nav mode!"),
        (CommChannelKind.Secondary, "DISC", -1, "Mako", "#B197FC", "Hey who still needs a medpen in hangar two before we quantum out?"),
        (CommChannelKind.PrimarySrs, "SRS·R2 30.0", 2, "XO Kael", "#69DB7C", "Alpha Flight on Radio 2, Mantis snare is hot, hold formation at three kilometers.")
    };

    public MainWindow()
    {
        _isLoadingUi = true;
        _whisperService = new WhisperService(_squadRoster, _discordIpc, _srsTelemetry);
        _xeneonBridge = new XeneonBridgeService(_discordIpc, _settingsService);

        InitializeComponent();

        RosterProfilesList.ItemsSource = _rosterMembers;

        var settings = _settingsService.Load();
        _whisperService.SettingsProvider = () => _settingsService.Current;
        _discordIpc.CredentialsProvider = () =>
        {
            var cur = _settingsService.Current;
            return (cur.DiscordClientId, cur.DiscordRedirectUri, cur.DiscordClientSecret);
        };
        _discordIpc.InitialTextChannelProvider = () =>
        {
            var cur = _settingsService.Current;
            return (cur.LastXeneonTextGuildId, cur.LastXeneonTextChannelId);
        };

        _primaryPipeline = new AudioPipelineChannel(CommChannelKind.PrimarySrs, _whisperService.QueueWriter)
        {
            SourceLabel = "SRS"
        };
        _secondaryPipeline = new AudioPipelineChannel(CommChannelKind.Secondary, _whisperService.QueueWriter)
        {
            SourceLabel = "DISC"
        };

        WireEvents();
        PopulateUiFromSettings(settings);
        RefreshRosterUi();
        _isLoadingUi = false;

        Loaded += MainWindow_Loaded;
        IsVisibleChanged += (_, _) => _isMainUiVisible = IsVisible && WindowState != WindowState.Minimized;
        StateChanged += (_, _) => _isMainUiVisible = IsVisible && WindowState != WindowState.Minimized;
    }

    private void WireEvents()
    {
        _whisperService.ModelStatusChanged += (status, pct) =>
        {
            _xeneonBridge.UpdateWhisperModelStatus(status, _whisperService.IsModelReady, _whisperService.IsUsingGpu);
            Dispatcher.BeginInvoke(() =>
            {
                EngineFooterStatus.Text = status;
                if (pct.HasValue && pct.Value < 99.9)
                {
                    ModelDownloadBar.Visibility = Visibility.Visible;
                    ModelDownloadBar.IsIndeterminate = false;
                    ModelDownloadBar.Value = pct.Value;
                }
                else
                {
                    ModelDownloadBar.Visibility = Visibility.Collapsed;
                }
            });
        };

        _whisperService.MessageTranscribed += msg =>
        {
            Dispatcher.BeginInvoke(() => BroadcastCommMessage(msg));
        };

        _discordIpc.StatusChanged += (status, connected) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                DiscordIpcStatusText.Text = status;
                DiscordIpcStatusText.Foreground = connected ? ConnectedBrush : StandbyBrush;
                ConnectDiscordIpcBtn.Content = connected ? "⚡ IPC Connected" : "⚡ Connect Discord IPC";
                DisconnectDiscordIpcBtn.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
                if (connected)
                    IpcSetupPanel.Visibility = Visibility.Collapsed;
            });
        };

        _discordIpc.LiveSpeakerStarted += (uid, displayName) =>
        {
            _squadRoster.ResolveCaller(uid, displayName);
            if (!_isMainUiVisible)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                DiscordLiveActivityText.Text = $"⚡ Live Speaker: {displayName}";
            });
        };

        _srsTelemetry.StatusChanged += (status, connected) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                var brush = connected ? ConnectedBrush : UnlockedHudBrush;
                SrsTelemetryStatusText.Text = status;
                SrsTelemetryStatusText.Foreground = brush;
                Tab4SrsStatusText.Text = status;
                Tab4SrsStatusText.Foreground = brush;
            });
        };

        _srsTelemetry.LiveTransmitterDetected += (callsign, badge) =>
        {
            if (!_isMainUiVisible)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                string rxText = $"⚡ SRS Live RX: {callsign} [{badge}]";
                SrsTelemetryStatusText.Text = rxText;
                SrsTelemetryStatusText.Foreground = ConnectedBrush;
                Tab4SrsStatusText.Text = rxText;
                Tab4SrsStatusText.Foreground = ConnectedBrush;
            });
        };

        _squadRoster.RosterChanged += () =>
            Dispatcher.BeginInvoke(RefreshRosterUi);

        _squadRoster.MemberUpdated += (id, member) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _overlayWindow?.UpdateSpeakerInFeed(id, member);
                _secondaryOverlayWindow?.UpdateSpeakerInFeed(id, member);
            });
        };

        _primaryPipeline.StatusChanged += status =>
            Dispatcher.BeginInvoke(() => PrimaryStatusText.Text = status);

        _secondaryPipeline.StatusChanged += status =>
        {
            _xeneonBridge.UpdateDiscordCaptureStatus(_secondaryPipeline.IsRunning, status);
            Dispatcher.BeginInvoke(() => SecondaryStatusText.Text = status);
        };

        _primaryPipeline.LevelUpdated += (norm, db, speech) =>
        {
            int sFlag = speech ? 1 : 0;
            if (_lastPrimarySpeech != sFlag)
            {
                _lastPrimarySpeech = sFlag;
                _overlayWindow?.SetSpeechActiveIndicator(speech);
                _secondaryOverlayWindow?.SetSpeechActiveIndicator(speech);
            }

            if (!_isMainUiVisible)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                PrimaryVuBar.Value = norm;
                PrimaryDbText.Text = $"{db:F1} dB";
                PrimaryVuBar.Foreground = speech ? VuSpeechBrush : VuIdleBrush;
            });
        };

        _secondaryPipeline.LevelUpdated += (norm, db, speech) =>
        {
            _xeneonBridge.UpdateDiscordAudioLevel(norm, db, speech);
            if (!_isMainUiVisible)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                SecondaryVuBar.Value = norm;
                SecondaryDbText.Text = $"{db:F1} dB";
            });
        };

        _xeneonBridge.StatusChanged += (status, clients) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (XeneonBridgeStatusText != null)
                {
                    XeneonBridgeStatusText.Text = status;
                    XeneonBridgeStatusText.Foreground = clients > 0 ? ConnectedBrush : UnlockedHudBrush;
                }
            });
        };

        _xeneonBridge.SetDiscordTranscriptionHandler = async enabled =>
        {
            await Dispatcher.InvokeAsync(async () => await SetDiscordTranscriptionEnabledAsync(enabled)).Task.Unwrap();
        };

        _xeneonBridge.TriggerDiscordConnectHandler = async forceReauth =>
        {
            var cur = _settingsService.Current;
            if (string.IsNullOrWhiteSpace(cur.DiscordClientId))
                return false;
            return await _discordIpc.ConnectInteractiveAsync(
                cur.DiscordClientId,
                cur.DiscordRedirectUri,
                cur.DiscordClientSecret,
                forceReauth: forceReauth).ConfigureAwait(false);
        };

        _xeneonBridge.PersistSelectedTextChannelHandler = (guildId, channelId) =>
        {
            var cur = _settingsService.Current;
            cur.LastXeneonTextGuildId = guildId ?? string.Empty;
            cur.LastXeneonTextChannelId = channelId ?? string.Empty;
            _settingsService.Save();
        };

        _xeneonBridge.ClearTranscriptsHandler = () =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _overlayWindow?.ClearMessages();
                _secondaryOverlayWindow?.ClearMessages();
            });
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;
        SyncPipelineVadSettings(s);

        _overlayWindow = new OverlayWindow(_settingsService);
        _overlayWindow.RequestToggleLock += ToggleOverlayLock;
        _overlayWindow.RequestCycleEarCup += CyclePrimaryEarCup;
        _overlayWindow.RequestCycleSplitMode += CycleHudSplitMode;
        _overlayWindow.RequestCycleSplitLayout += CycleHudSplitLayout;
        _overlayWindow.RequestClearAllFeeds += ClearAllOverlayFeeds;
        _overlayWindow.OverlaySizeChanged += OnOverlayDraggedSizeChanged;
        if (s.OverlayVisible)
            _overlayWindow.Show();

        SyncAllOverlaysAppearance(s);
        UpdateTopBarButtons();

        _hotkeyManager.Attach(this);
        _hotkeyManager.Register(GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_SHIFT, GlobalHotkeyManager.VK_L, ToggleOverlayLock);
        _hotkeyManager.Register(GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_SHIFT, GlobalHotkeyManager.VK_O, ToggleOverlayVisibility);
        _hotkeyManager.Register(GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_SHIFT, GlobalHotkeyManager.VK_E, CyclePrimaryEarCup);

        RefreshTargetsList();
        ApplyBothEarCups();

        _srsTelemetry.IsEnabled = s.EnableSrsNativeTelemetry;
        _srsTelemetry.Start();
        _discordIpc.StartBackgroundSupervisor();
        if (s.EnableXeneonBridge)
        {
            _xeneonBridge.Start(s.XeneonBridgePort);
        }
        _whisperService.StartWorker();
        _ = Task.Run(() => _whisperService.EnsureModelLoadedAsync(s.ModelTier, s.UseGpuAcceleration, s.TacticalVocabularyPrompt));

        _watchdogTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(8.0)
        };
        _watchdogTimer.Tick += WatchdogTimer_Tick;
        _watchdogTimer.Start();

        await TryAutoAttachPipelinesAsync();
    }

    private void OnOverlayDraggedSizeChanged(double width, double height)
    {
        bool prev = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            HudWidthSlider.Value = Math.Clamp(width, HudWidthSlider.Minimum, HudWidthSlider.Maximum);
            HudHeightSlider.Value = Math.Clamp(height, HudHeightSlider.Minimum, HudHeightSlider.Maximum);
            HudWidthLabel.Text = $"{width:F0} px";
            HudHeightLabel.Text = $"{height:F0} px";
        }
        finally
        {
            _isLoadingUi = prev;
        }
    }

    private void RefreshRosterUi()
    {
        _rosterMembers.Clear();
        foreach (var m in _squadRoster.GetSnapshot())
            _rosterMembers.Add(m);
    }

    private void PopulateUiFromSettings(AppSettings s)
    {
        bool prev = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            AutoAttachPrimaryCheck.IsChecked = s.AutoAttachPrimary;
            EnableSrsTelemetryCheck.IsChecked = s.EnableSrsNativeTelemetry;
            Tab4SrsTelemetryCheck.IsChecked = s.EnableSrsNativeTelemetry;
            ShowSrsRadioFreqCheck.IsChecked = s.ShowSrsRadioChannelOnHud;
            PrimaryCupLeft.IsChecked = s.PrimaryEarCup == EarCupMode.LeftOnly;
            PrimaryCupBoth.IsChecked = s.PrimaryEarCup == EarCupMode.Both;
            PrimaryCupRight.IsChecked = s.PrimaryEarCup == EarCupMode.RightOnly;
            PrimaryVolSlider.Value = s.PrimaryMasterVolume;
            PrimaryVolLabel.Text = $"{s.PrimaryMasterVolume * 100:F0}%";

            EnableSecondaryTranscribeCheck.IsChecked = s.EnableSecondaryTranscription;
            Tab4TranscribeDiscordCheck.IsChecked = s.EnableSecondaryTranscription;
            SecondaryCupLeft.IsChecked = s.SecondaryEarCup == EarCupMode.LeftOnly;
            SecondaryCupBoth.IsChecked = s.SecondaryEarCup == EarCupMode.Both;
            SecondaryCupRight.IsChecked = s.SecondaryEarCup == EarCupMode.RightOnly;
            SecondaryVolSlider.Value = s.SecondaryMasterVolume;
            SecondaryVolLabel.Text = $"{s.SecondaryMasterVolume * 100:F0}%";
            RestoreOnExitCheck.IsChecked = s.RestoreAudioBalanceOnExit;

            HudWidthSlider.Value = Math.Clamp(s.OverlayWidth, 270, 1400);
            HudHeightSlider.Value = Math.Clamp(s.OverlayHeight, 125, 1000);
            HudWidthLabel.Text = $"{s.OverlayWidth:F0} px";
            HudHeightLabel.Text = $"{s.OverlayHeight:F0} px";

            BoxOpacitySlider.Value = s.BoxBackgroundOpacity;
            BorderOpacitySlider.Value = s.BoxBorderOpacity;
            SrsTextOpacitySlider.Value = s.SrsTextOpacity;
            SecondaryTextOpacitySlider.Value = s.SecondaryTextOpacity;
            FontSizeSlider.Value = s.OverlayFontSize;
            AutoFadeSlider.Value = s.AutoFadeSeconds;
            MaxMsgSlider.Value = s.MaxMessages;

            HudSplitModeCombo.SelectedIndex = Math.Clamp((int)s.SplitMode, 0, 3);
            HudSplitLayoutCombo.SelectedIndex = Math.Clamp((int)s.SplitLayout, 0, 2);
            HudSplitLayoutCombo.IsEnabled = s.SplitMode != HudSplitMode.Unified;

            ShowTimestampsCheck.IsChecked = s.ShowTimestamps;
            ShowBadgesCheck.IsChecked = s.ShowChannelBadges;
            DropShadowCheck.IsChecked = s.EnableTextDropShadow;

            UseGpuCheck.IsChecked = s.UseGpuAcceleration;
            InterimPreviewCheck.IsChecked = s.EnableLiveInterimPreview;
            ModelTierCombo.SelectedIndex = Math.Clamp((int)s.ModelTier, 0, 3);
            VadThresholdSlider.Value = s.VadThresholdDb;
            SilenceSplitSlider.Value = s.SilenceSplitMs;
            MaxChunkSlider.Value = s.MaxSegmentSeconds;

            DiscordClientIdInput.Text = s.DiscordClientId;
            DiscordRedirectUriInput.Text = string.IsNullOrWhiteSpace(s.DiscordRedirectUri)
                ? "http://127.0.0.1/callback"
                : s.DiscordRedirectUri;
            DiscordClientSecretInput.Text = s.DiscordClientSecret;

            PriorityKeywordsBox.Text = string.Join(", ", s.PriorityKeywords);
            VocabPromptBox.Text = s.TacticalVocabularyPrompt;

            UpdateSliderLabels(s);
            LoadCurrentColorTargetIntoWheel();
        }
        finally
        {
            _isLoadingUi = prev;
        }
    }

    private void RefreshTargetsList()
    {
        bool prev = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            _discoveredTargets = _panService.DiscoverTargets();
            PrimaryTargetCombo.ItemsSource = _discoveredTargets;
            SecondaryTargetCombo.ItemsSource = _discoveredTargets;

            var s = _settingsService.Current;
            var pMatch = _discoveredTargets.FirstOrDefault(t =>
                t.Mode == CaptureSourceMode.ProcessLoopback &&
                t.ProcessName.Contains(s.PrimaryProcessPattern, StringComparison.OrdinalIgnoreCase));
            PrimaryTargetCombo.SelectedItem = pMatch ?? _discoveredTargets.FirstOrDefault();

            var sMatch = _discoveredTargets.FirstOrDefault(t =>
                t.Mode == CaptureSourceMode.ProcessLoopback &&
                t.ProcessName.Contains(s.SecondaryProcessPattern, StringComparison.OrdinalIgnoreCase));
            SecondaryTargetCombo.SelectedItem = sMatch
                ?? _discoveredTargets.FirstOrDefault(t => !ReferenceEquals(t, PrimaryTargetCombo.SelectedItem))
                ?? _discoveredTargets.FirstOrDefault();
        }
        finally
        {
            _isLoadingUi = prev;
        }
    }

    private async void WatchdogTimer_Tick(object? sender, EventArgs e)
    {
        if (_watchdogRunning)
            return;

        _watchdogRunning = true;
        try
        {
            await TryAutoAttachPipelinesAsync();

            var s = _settingsService.Current;
            bool needPrimaryPan = s.PrimaryEarCup != EarCupMode.Both || Math.Abs(s.PrimaryMasterVolume - 1.0f) > 0.01f;
            bool needSecondaryPan = s.SecondaryEarCup != EarCupMode.Both || Math.Abs(s.SecondaryMasterVolume - 1.0f) > 0.01f;
            if (!needPrimaryPan && !needSecondaryPan)
                return;

            var pSelected = PrimaryTargetCombo?.SelectedItem as AudioTargetInfo;
            var sSelected = SecondaryTargetCombo?.SelectedItem as AudioTargetInfo;
            int? pPid = pSelected?.Mode == CaptureSourceMode.ProcessLoopback ? pSelected.ProcessId : null;
            string pPattern = pSelected?.Mode == CaptureSourceMode.ProcessLoopback ? pSelected.ProcessName : s.PrimaryProcessPattern;
            string sPattern = sSelected?.Mode == CaptureSourceMode.ProcessLoopback ? sSelected.ProcessName : s.SecondaryProcessPattern;

            var pCup = s.PrimaryEarCup;
            var pVol = s.PrimaryMasterVolume;
            var sCup = s.SecondaryEarCup;
            var sVol = s.SecondaryMasterVolume;

            var (pStatus, sStatus) = await Task.Run(() =>
            {
                string? ps = needPrimaryPan
                    ? _panService.ApplyEarCupAndVolume(pPattern, pPid, pCup, pVol).StatusText
                    : null;
                string? ss = needSecondaryPan
                    ? _panService.ApplyEarCupAndVolume(sPattern, null, sCup, sVol).StatusText
                    : null;
                return (ps, ss);
            });

            if (pStatus != null && PrimaryPanStatusText != null && PrimaryPanStatusText.Text != pStatus)
                PrimaryPanStatusText.Text = pStatus;
            if (sStatus != null && SecondaryPanStatusText != null && SecondaryPanStatusText.Text != sStatus)
                SecondaryPanStatusText.Text = sStatus;
        }
        finally
        {
            _watchdogRunning = false;
        }
    }

    private async Task TryAutoAttachPipelinesAsync()
    {
        var s = _settingsService.Current;
        bool checkPrimary = s.AutoAttachPrimary;
        bool checkSecondary = s.EnableSecondaryTranscription;
        if (!checkPrimary && !checkSecondary)
        {
            if (_secondaryPipeline.IsRunning)
                _secondaryPipeline.Stop();
            return;
        }

        string primaryPattern = s.PrimaryProcessPattern;
        string secondaryPattern = s.SecondaryProcessPattern;
        int? curPrimaryPid = _primaryPipeline.IsRunning && _primaryPipeline.CurrentTarget is { Mode: CaptureSourceMode.ProcessLoopback } cp
            ? cp.ProcessId
            : null;
        int? curSecondaryPid = _secondaryPipeline.IsRunning && _secondaryPipeline.CurrentTarget is { Mode: CaptureSourceMode.ProcessLoopback } cs
            ? cs.ProcessId
            : null;

        var (srsMatch, freshDisc, primaryPidAlive, secondaryPidAlive) = await Task.Run(() =>
        {
            var pMatch = checkPrimary ? _panService.FindBestProcessMatch(primaryPattern) : null;
            var sMatch = checkSecondary ? _panService.FindBestProcessMatch(secondaryPattern) : null;
            bool pAlive = curPrimaryPid.HasValue && IsPidRunning(curPrimaryPid.Value);
            bool sAlive = curSecondaryPid.HasValue && IsPidRunning(curSecondaryPid.Value);
            return (pMatch, sMatch, pAlive, sAlive);
        });

        if (checkPrimary)
        {
            bool stillAlive = _primaryPipeline.IsRunning &&
                              _primaryPipeline.CurrentTarget is { Mode: CaptureSourceMode.ProcessLoopback } cur &&
                              primaryPidAlive &&
                              (srsMatch == null || cur.ProcessId == srsMatch.ProcessId);

            if (!stillAlive)
            {
                if (srsMatch != null)
                {
                    await _primaryPipeline.StartAsync(srsMatch);
                    PrimaryStartStopBtn.Content = "Stop Capture";
                }
                else
                {
                    if (_primaryPipeline.IsRunning)
                        _primaryPipeline.Stop();
                    PrimaryStatusText.Text = $"Waiting for {s.PrimaryProcessPattern}.exe… (launch SRS anytime)";
                    PrimaryStartStopBtn.Content = "Attach Selected";
                }
            }
        }

        if (checkSecondary)
        {
            // Respect explicit manual non-process capture (e.g. a dedicated hardware input/output device)
            if (_secondaryPipeline.IsRunning &&
                _secondaryPipeline.CurrentTarget is { Mode: not CaptureSourceMode.ProcessLoopback })
            {
                return;
            }

            bool secStillAlive = _secondaryPipeline.IsRunning &&
                                 _secondaryPipeline.CurrentTarget is { Mode: CaptureSourceMode.ProcessLoopback } curSec &&
                                 secondaryPidAlive &&
                                 (freshDisc == null || curSec.ProcessId == freshDisc.ProcessId);

            if (!secStillAlive)
            {
                if (freshDisc != null)
                {
                    await _secondaryPipeline.StartAsync(freshDisc);
                }
                else
                {
                    if (_secondaryPipeline.IsRunning)
                        _secondaryPipeline.Stop();
                    SecondaryStatusText.Text = $"Waiting for {s.SecondaryProcessPattern}.exe… (launch Discord anytime)";
                }
            }
        }
        else if (_secondaryPipeline.IsRunning)
        {
            _secondaryPipeline.Stop();
            SecondaryStatusText.Text = "Stereo mixer active · HUD transcription optional";
        }
    }

    private static bool IsPidRunning(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyBothEarCups()
    {
        ApplyPrimaryEarCup();
        ApplySecondaryEarCup();
    }

    private void ApplyPrimaryEarCup()
    {
        if (PrimaryTargetCombo == null || PrimaryPanStatusText == null)
            return;

        var s = _settingsService.Current;
        int? pid = (PrimaryTargetCombo.SelectedItem as AudioTargetInfo)?.Mode == CaptureSourceMode.ProcessLoopback
            ? (PrimaryTargetCombo.SelectedItem as AudioTargetInfo)?.ProcessId
            : null;
        string pattern = (PrimaryTargetCombo.SelectedItem as AudioTargetInfo)?.Mode == CaptureSourceMode.ProcessLoopback
            ? (PrimaryTargetCombo.SelectedItem as AudioTargetInfo)!.ProcessName
            : s.PrimaryProcessPattern;

        var res = _panService.ApplyEarCupAndVolume(pattern, pid, s.PrimaryEarCup, s.PrimaryMasterVolume);
        PrimaryPanStatusText.Text = res.StatusText;
    }

    private void ApplySecondaryEarCup()
    {
        if (SecondaryTargetCombo == null || SecondaryPanStatusText == null)
            return;

        var s = _settingsService.Current;
        string pattern = (SecondaryTargetCombo.SelectedItem as AudioTargetInfo)?.Mode == CaptureSourceMode.ProcessLoopback
            ? (SecondaryTargetCombo.SelectedItem as AudioTargetInfo)!.ProcessName
            : s.SecondaryProcessPattern;

        var res = _panService.ApplyEarCupAndVolume(pattern, null, s.SecondaryEarCup, s.SecondaryMasterVolume);
        SecondaryPanStatusText.Text = res.StatusText;
    }

    private void CyclePrimaryEarCup()
    {
        var s = _settingsService.Current;
        s.PrimaryEarCup = s.PrimaryEarCup switch
        {
            EarCupMode.Both => EarCupMode.LeftOnly,
            EarCupMode.LeftOnly => EarCupMode.RightOnly,
            _ => EarCupMode.Both
        };

        _isLoadingUi = true;
        PrimaryCupLeft.IsChecked = s.PrimaryEarCup == EarCupMode.LeftOnly;
        PrimaryCupBoth.IsChecked = s.PrimaryEarCup == EarCupMode.Both;
        PrimaryCupRight.IsChecked = s.PrimaryEarCup == EarCupMode.RightOnly;
        _isLoadingUi = false;

        ApplyPrimaryEarCup();
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void ToggleOverlayLock()
    {
        var s = _settingsService.Current;
        s.OverlayClickThrough = !s.OverlayClickThrough;
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
        UpdateTopBarButtons();
    }

    private void ToggleOverlayVisibility()
    {
        if (_overlayWindow == null) return;
        var s = _settingsService.Current;
        s.OverlayVisible = !_overlayWindow.IsVisible;
        if (s.OverlayVisible)
        {
            _overlayWindow.Show();
            SyncAllOverlaysAppearance(s);
        }
        else
        {
            _overlayWindow.Hide();
            _secondaryOverlayWindow?.Hide();
        }
        _settingsService.Save();
        UpdateTopBarButtons();
    }

    private void BroadcastCommMessage(CommMessage msg)
    {
        _overlayWindow?.AppendOrUpdateMessage(msg);
        _secondaryOverlayWindow?.AppendOrUpdateMessage(msg);
        _xeneonBridge.PublishCommMessage(msg);
    }

    private void ClearAllOverlayFeeds()
    {
        _overlayWindow?.ClearMessages();
        _secondaryOverlayWindow?.ClearMessages();
        _xeneonBridge.ClearTranscripts();
    }

    private void SyncAllOverlaysAppearance(AppSettings s)
    {
        bool needPopout = s.SplitMode != HudSplitMode.Unified && s.SplitLayout == HudSplitLayout.PopoutSecondBox;
        if (needPopout)
        {
            if (_secondaryOverlayWindow == null)
            {
                _secondaryOverlayWindow = new OverlayWindow(_settingsService, isPopoutSecondary: true);
                _secondaryOverlayWindow.RequestToggleLock += ToggleOverlayLock;
                _secondaryOverlayWindow.RequestDockSecondary += DockSecondaryOverlayIntoMain;
                _secondaryOverlayWindow.RequestClearAllFeeds += ClearAllOverlayFeeds;
                if (_overlayWindow != null)
                    _secondaryOverlayWindow.SyncHistory(_overlayWindow.RawMessagesSnapshot);
            }

            if (s.OverlayVisible && (_overlayWindow?.IsVisible ?? true))
            {
                if (!_secondaryOverlayWindow.IsVisible)
                    _secondaryOverlayWindow.Show();
            }
            else
            {
                _secondaryOverlayWindow.Hide();
            }

            _secondaryOverlayWindow.ApplyAppearance(s);
        }
        else if (_secondaryOverlayWindow != null && _secondaryOverlayWindow.IsVisible)
        {
            _secondaryOverlayWindow.Hide();
        }

        _overlayWindow?.ApplyAppearance(s);
    }

    private void CycleHudSplitMode()
    {
        var s = _settingsService.Current;
        s.SplitMode = s.SplitMode switch
        {
            HudSplitMode.Unified => HudSplitMode.ChannelSrsVsDiscord,
            HudSplitMode.ChannelSrsVsDiscord => HudSplitMode.PriorityCmdVsGeneral,
            HudSplitMode.PriorityCmdVsGeneral => HudSplitMode.SrsPrimaryRadioVsOtherNets,
            _ => HudSplitMode.Unified
        };

        SyncSplitComboUi(s);
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void CycleHudSplitLayout()
    {
        var s = _settingsService.Current;
        s.SplitLayout = s.SplitLayout switch
        {
            HudSplitLayout.StackedTopBottom => HudSplitLayout.SideBySideLeftRight,
            HudSplitLayout.SideBySideLeftRight => HudSplitLayout.PopoutSecondBox,
            _ => HudSplitLayout.StackedTopBottom
        };

        SyncSplitComboUi(s);
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void DockSecondaryOverlayIntoMain()
    {
        var s = _settingsService.Current;
        s.SplitLayout = HudSplitLayout.StackedTopBottom;
        SyncSplitComboUi(s);
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void SyncSplitComboUi(AppSettings s)
    {
        bool prev = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            HudSplitModeCombo.SelectedIndex = Math.Clamp((int)s.SplitMode, 0, 3);
            HudSplitLayoutCombo.SelectedIndex = Math.Clamp((int)s.SplitLayout, 0, 2);
            HudSplitLayoutCombo.IsEnabled = s.SplitMode != HudSplitMode.Unified;
        }
        finally
        {
            _isLoadingUi = prev;
        }
    }

    private void UpdateTopBarButtons()
    {
        var s = _settingsService.Current;
        ToggleOverlayVisBtn.Content = (_overlayWindow?.IsVisible ?? true) ? "Hide Overlay" : "Show Overlay";

        if (s.OverlayClickThrough)
        {
            ToggleLockBtn.Content = "🔒 HUD Locked (Click-Through ON)";
            ToggleLockBtn.Background = LockedHudBrush;
        }
        else
        {
            ToggleLockBtn.Content = "🔓 HUD Unlocked (Drag & Resize)";
            ToggleLockBtn.Background = UnlockedHudBrush;
        }
    }

    // === UI Event Handlers ===

    private void SimulateCommBtn_Click(object sender, RoutedEventArgs e)
    {
        var sample = SampleComms[_simIndex % SampleComms.Length];
        _simIndex++;

        var s = _settingsService.Current;
        var (isPrio, kw) = TacticalClassifier.CheckPriority(sample.Text, s.PriorityKeywords);
        string srcLabel = (sample.Kind == CommChannelKind.PrimarySrs && !s.ShowSrsRadioChannelOnHud) ? "SRS" : sample.Source;

        BroadcastCommMessage(new CommMessage
        {
            Channel = sample.Kind,
            SourceLabel = srcLabel,
            SrsRadioIndex = sample.RadioIdx,
            SpeakerLabel = sample.Speaker,
            SpeakerColorHex = sample.Color,
            Text = sample.Text,
            IsPriority = isPrio,
            MatchedKeyword = kw
        });
    }

    private void ToggleOverlayVisBtn_Click(object sender, RoutedEventArgs e) => ToggleOverlayVisibility();
    private void ToggleLockBtn_Click(object sender, RoutedEventArgs e) => ToggleOverlayLock();
    private void RefreshTargetsBtn_Click(object sender, RoutedEventArgs e) => RefreshTargetsList();

    private async void PrimaryStartStopBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_primaryPipeline.IsRunning)
        {
            _settingsService.Current.AutoAttachPrimary = false;
            _isLoadingUi = true;
            AutoAttachPrimaryCheck.IsChecked = false;
            _isLoadingUi = false;
            _primaryPipeline.Stop();
            PrimaryStatusText.Text = "Capture paused.";
            PrimaryStartStopBtn.Content = "Attach Selected";
            _settingsService.Save();
            return;
        }

        if (PrimaryTargetCombo.SelectedItem is AudioTargetInfo target)
        {
            await _primaryPipeline.StartAsync(target);
            if (_primaryPipeline.IsRunning)
                PrimaryStartStopBtn.Content = "Stop Capture";
            ApplyPrimaryEarCup();
        }
    }

    private async void PrimaryTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || PrimaryTargetCombo.SelectedItem is not AudioTargetInfo target)
            return;

        if (target.Mode == CaptureSourceMode.ProcessLoopback)
        {
            _settingsService.Current.PrimaryProcessPattern = target.ProcessName;
            _settingsService.Save();
        }

        await _primaryPipeline.StartAsync(target);
        if (_primaryPipeline.IsRunning)
            PrimaryStartStopBtn.Content = "Stop Capture";
        ApplyPrimaryEarCup();
    }

    private async void SecondaryTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || SecondaryTargetCombo.SelectedItem is not AudioTargetInfo target)
            return;

        if (target.Mode == CaptureSourceMode.ProcessLoopback)
        {
            _settingsService.Current.SecondaryProcessPattern = target.ProcessName;
            _settingsService.Save();
        }

        ApplySecondaryEarCup();
        if (_settingsService.Current.EnableSecondaryTranscription)
        {
            await _secondaryPipeline.StartAsync(target);
        }
    }

    private async void AutoAttachPrimaryCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settingsService.Current.AutoAttachPrimary = AutoAttachPrimaryCheck.IsChecked == true;
        if (_settingsService.Current.AutoAttachPrimary)
            _settingsService.Current.PrimaryProcessPattern = "SR-ClientRadio";
        _settingsService.Save();
        await TryAutoAttachPipelinesAsync();
    }

    private void SrsTelemetrySettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        ApplySrsTelemetryToggle(EnableSrsTelemetryCheck.IsChecked == true, ShowSrsRadioFreqCheck.IsChecked == true);
    }

    private void Tab4SrsTelemetryCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        ApplySrsTelemetryToggle(Tab4SrsTelemetryCheck.IsChecked == true, _settingsService.Current.ShowSrsRadioChannelOnHud);
    }

    private void ApplySrsTelemetryToggle(bool enabled, bool showFreqBadge)
    {
        var s = _settingsService.Current;
        s.EnableSrsNativeTelemetry = enabled;
        s.ShowSrsRadioChannelOnHud = showFreqBadge;

        _isLoadingUi = true;
        EnableSrsTelemetryCheck.IsChecked = enabled;
        Tab4SrsTelemetryCheck.IsChecked = enabled;
        ShowSrsRadioFreqCheck.IsChecked = showFreqBadge;
        _isLoadingUi = false;

        _srsTelemetry.IsEnabled = enabled;
        if (!enabled)
        {
            SrsTelemetryStatusText.Text = "SRS Native Telemetry paused.";
            Tab4SrsStatusText.Text = "SRS Native Telemetry paused.";
        }
        _settingsService.Save();
    }

    private async void EnableSecondaryTranscribeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        await SetDiscordTranscriptionEnabledAsync(EnableSecondaryTranscribeCheck.IsChecked == true);
    }

    private async void Tab4TranscribeDiscordCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        await SetDiscordTranscriptionEnabledAsync(Tab4TranscribeDiscordCheck.IsChecked == true);
    }

    private async Task SetDiscordTranscriptionEnabledAsync(bool enabled)
    {
        var s = _settingsService.Current;
        s.EnableSecondaryTranscription = enabled;

        _isLoadingUi = true;
        EnableSecondaryTranscribeCheck.IsChecked = enabled;
        Tab4TranscribeDiscordCheck.IsChecked = enabled;
        _isLoadingUi = false;

        SyncPipelineVadSettings(s);
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);

        if (enabled)
        {
            if (!_secondaryPipeline.IsRunning)
            {
                var freshDisc = await Task.Run(() => _panService.FindBestProcessMatch(s.SecondaryProcessPattern));
                var target = freshDisc ?? (SecondaryTargetCombo.SelectedItem as AudioTargetInfo);
                if (target != null)
                    await _secondaryPipeline.StartAsync(target);
            }
        }
        else
        {
            _secondaryPipeline.Stop();
            SecondaryStatusText.Text = "Stereo mixer active · HUD transcription optional";
        }

        _xeneonBridge.UpdateDiscordCaptureStatus(_secondaryPipeline.IsRunning, SecondaryStatusText.Text);
    }

    private void PrimaryCup_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        if (PrimaryCupLeft.IsChecked == true) s.PrimaryEarCup = EarCupMode.LeftOnly;
        else if (PrimaryCupRight.IsChecked == true) s.PrimaryEarCup = EarCupMode.RightOnly;
        else s.PrimaryEarCup = EarCupMode.Both;

        ApplyPrimaryEarCup();
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void SecondaryCup_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        if (SecondaryCupLeft.IsChecked == true) s.SecondaryEarCup = EarCupMode.LeftOnly;
        else if (SecondaryCupRight.IsChecked == true) s.SecondaryEarCup = EarCupMode.RightOnly;
        else s.SecondaryEarCup = EarCupMode.Both;

        ApplySecondaryEarCup();
        _settingsService.Save();
    }

    private void PrimaryVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        _settingsService.Current.PrimaryMasterVolume = (float)e.NewValue;
        PrimaryVolLabel.Text = $"{e.NewValue * 100:F0}%";
        ApplyPrimaryEarCup();
        _settingsService.Save();
    }

    private void SecondaryVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        _settingsService.Current.SecondaryMasterVolume = (float)e.NewValue;
        SecondaryVolLabel.Text = $"{e.NewValue * 100:F0}%";
        ApplySecondaryEarCup();
        _settingsService.Save();
    }

    private void PresetSrsLeftDiscordRight_Click(object sender, RoutedEventArgs e) =>
        SetSplitPreset(EarCupMode.LeftOnly, EarCupMode.RightOnly);

    private void PresetSrsRightDiscordLeft_Click(object sender, RoutedEventArgs e) =>
        SetSplitPreset(EarCupMode.RightOnly, EarCupMode.LeftOnly);

    private void PresetResetBothEars_Click(object sender, RoutedEventArgs e) =>
        SetSplitPreset(EarCupMode.Both, EarCupMode.Both);

    private void SetSplitPreset(EarCupMode primary, EarCupMode secondary)
    {
        var s = _settingsService.Current;
        s.PrimaryEarCup = primary;
        s.SecondaryEarCup = secondary;

        _isLoadingUi = true;
        PrimaryCupLeft.IsChecked = primary == EarCupMode.LeftOnly;
        PrimaryCupBoth.IsChecked = primary == EarCupMode.Both;
        PrimaryCupRight.IsChecked = primary == EarCupMode.RightOnly;

        SecondaryCupLeft.IsChecked = secondary == EarCupMode.LeftOnly;
        SecondaryCupBoth.IsChecked = secondary == EarCupMode.Both;
        SecondaryCupRight.IsChecked = secondary == EarCupMode.RightOnly;
        _isLoadingUi = false;

        ApplyBothEarCups();
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void RestoreOnExitCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settingsService.Current.RestoreAudioBalanceOnExit = RestoreOnExitCheck.IsChecked == true;
        _settingsService.Save();
    }

    // === Tab 2: HUD Size, Split & Colors Handlers ===

    private void HudSizeSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || HudWidthSlider == null || HudHeightSlider == null)
            return;

        double w = Math.Round(HudWidthSlider.Value);
        double h = Math.Round(HudHeightSlider.Value);
        HudWidthLabel.Text = $"{w:F0} px";
        HudHeightLabel.Text = $"{h:F0} px";

        var s = _settingsService.Current;
        s.OverlayWidth = w;
        s.OverlayHeight = h;
        _overlayWindow?.SetDimensionsFromSettings(w, h);
        _settingsService.Save();
    }

    private void ColorTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || HudColorWheel == null) return;
        LoadCurrentColorTargetIntoWheel();
    }

    private void LoadCurrentColorTargetIntoWheel()
    {
        if (ColorTargetCombo == null || HudColorWheel == null) return;
        var s = _settingsService.Current;

        string hex = ColorTargetCombo.SelectedIndex switch
        {
            0 => s.BoxBackgroundColorHex,
            1 => s.BoxBorderColorHex,
            2 => s.SrsTextColorHex,
            3 => s.SrsBadgeColorHex,
            4 => s.SecondaryTextColorHex,
            5 => s.PriorityAlertColorHex,
            _ => s.BoxBackgroundColorHex
        };

        var c = ColorHelpers.ParseHex(hex, Colors.Cyan);
        ColorHelpers.RgbToHsv(c, out _, out _, out double v);

        bool prevLoading = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            HudColorWheel.SelectedColor = c;
            WheelBrightnessSlider.Value = Math.Max(0.04, v);
            ColorHexInput.Text = ColorHelpers.ToHexRgb(c);
            SelectedColorSwatch.Background = new SolidColorBrush(c);
        }
        finally
        {
            _isLoadingUi = prevLoading;
        }
    }

    private void HudColorWheel_ColorPicked(object? sender, Color picked)
    {
        if (_isLoadingUi) return;
        ApplyPickedColorToCurrentTarget(picked);
    }

    private void WheelBrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || HudColorWheel == null) return;
        HudColorWheel.Brightness = e.NewValue;
    }

    private void ApplyHexBtn_Click(object sender, RoutedEventArgs e)
    {
        var c = ColorHelpers.ParseHex(ColorHexInput.Text, HudColorWheel.SelectedColor);
        HudColorWheel.SelectedColor = c;
        ApplyPickedColorToCurrentTarget(c);
    }

    private void ApplyPickedColorToCurrentTarget(Color c)
    {
        string hex = ColorHelpers.ToHexRgb(c);
        ColorHexInput.Text = hex;
        SelectedColorSwatch.Background = new SolidColorBrush(c);

        var s = _settingsService.Current;
        switch (ColorTargetCombo.SelectedIndex)
        {
            case 0: s.BoxBackgroundColorHex = hex; break;
            case 1: s.BoxBorderColorHex = hex; break;
            case 2: s.SrsTextColorHex = hex; break;
            case 3: s.SrsBadgeColorHex = hex; break;
            case 4: s.SecondaryTextColorHex = hex; break;
            case 5: s.PriorityAlertColorHex = hex; break;
        }

        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void HudSplitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || HudSplitModeCombo == null || HudSplitLayoutCombo == null)
            return;

        var s = _settingsService.Current;
        s.SplitMode = (HudSplitMode)Math.Clamp(HudSplitModeCombo.SelectedIndex, 0, 3);
        s.SplitLayout = (HudSplitLayout)Math.Clamp(HudSplitLayoutCombo.SelectedIndex, 0, 2);
        HudSplitLayoutCombo.IsEnabled = s.SplitMode != HudSplitMode.Unified;

        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void AppearanceSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.BoxBackgroundOpacity = BoxOpacitySlider.Value;
        s.BoxBorderOpacity = BorderOpacitySlider.Value;
        s.SrsTextOpacity = SrsTextOpacitySlider.Value;
        s.SecondaryTextOpacity = SecondaryTextOpacitySlider.Value;
        s.OverlayFontSize = FontSizeSlider.Value;
        s.AutoFadeSeconds = (int)Math.Round(AutoFadeSlider.Value);
        s.MaxMessages = (int)Math.Round(MaxMsgSlider.Value);

        UpdateSliderLabels(s);
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void UpdateSliderLabels(AppSettings s)
    {
        if (BoxOpacityLabel == null) return;
        BoxOpacityLabel.Text = $"{s.BoxBackgroundOpacity * 100:F0}%";
        BorderOpacityLabel.Text = $"{s.BoxBorderOpacity * 100:F0}%";
        SrsTextOpacityLabel.Text = $"{s.SrsTextOpacity * 100:F0}%";
        SecondaryTextOpacityLabel.Text = $"{s.SecondaryTextOpacity * 100:F0}%";
        FontSizeLabel.Text = $"{s.OverlayFontSize:F0} px";
        AutoFadeLabel.Text = s.AutoFadeSeconds == 0 ? "Off" : $"{s.AutoFadeSeconds}s";
        MaxMsgLabel.Text = $"{s.MaxMessages}";

        if (VadThresholdLabel != null)
        {
            VadThresholdLabel.Text = $"{s.VadThresholdDb:F0} dB";
            SilenceSplitLabel.Text = $"{s.SilenceSplitMs} ms";
            MaxChunkLabel.Text = $"{s.MaxSegmentSeconds} sec";
        }
    }

    private void AppearanceToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.ShowTimestamps = ShowTimestampsCheck.IsChecked == true;
        s.ShowChannelBadges = ShowBadgesCheck.IsChecked == true;
        s.EnableTextDropShadow = DropShadowCheck.IsChecked == true;
        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void ThemeAegis_Click(object sender, RoutedEventArgs e) =>
        ApplyTheme("#09111A", 0.68, "#22B8CF", 0.45, "#E6FCF5", "#15AABF", "#FF922B");

    private void ThemeDrake_Click(object sender, RoutedEventArgs e) =>
        ApplyTheme("#140E08", 0.72, "#F08C00", 0.50, "#FFF3BF", "#F59F00", "#FF6B6B");

    private void ThemeCrusader_Click(object sender, RoutedEventArgs e) =>
        ApplyTheme("#0B1528", 0.62, "#74C0FC", 0.45, "#F8F9FA", "#4DABF7", "#FFD43B");

    private void ThemeGhost_Click(object sender, RoutedEventArgs e) =>
        ApplyTheme("#09111A", 0.0, "#22B8CF", 0.0, "#E6FCF5", "#22B8CF", "#FF922B");

    private void ApplyTheme(string bg, double bgOp, string border, double borderOp, string srsTxt, string srsBadge, string prio)
    {
        var s = _settingsService.Current;
        s.BoxBackgroundColorHex = bg;
        s.BoxBackgroundOpacity = bgOp;
        s.BoxBorderColorHex = border;
        s.BoxBorderOpacity = borderOp;
        s.SrsTextColorHex = srsTxt;
        s.SrsBadgeColorHex = srsBadge;
        s.PriorityAlertColorHex = prio;

        _isLoadingUi = true;
        BoxOpacitySlider.Value = bgOp;
        BorderOpacitySlider.Value = borderOp;
        UpdateSliderLabels(s);
        LoadCurrentColorTargetIntoWheel();
        _isLoadingUi = false;

        _settingsService.Save();
        SyncAllOverlaysAppearance(s);
    }

    private void ResetOverlayPositionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_overlayWindow == null) return;
        _overlayWindow.Left = 40;
        _overlayWindow.Top = 120;
        _overlayWindow.SetDimensionsFromSettings(480, 320);
        OnOverlayDraggedSizeChanged(480, 320);

        if (_secondaryOverlayWindow != null)
        {
            _secondaryOverlayWindow.Left = 534;
            _secondaryOverlayWindow.Top = 120;
            _secondaryOverlayWindow.SetDimensionsFromSettings(460, 320);
        }

        _settingsService.Current.OverlayLeft = 40;
        _settingsService.Current.OverlayTop = 120;
        _settingsService.Current.OverlayWidth = 480;
        _settingsService.Current.OverlayHeight = 320;
        _settingsService.Save();

        if (!_overlayWindow.IsVisible)
            ToggleOverlayVisibility();
    }

    private void ClearOverlayBtn_Click(object sender, RoutedEventArgs e) =>
        ClearAllOverlayFeeds();

    // === Tab 3: Whisper AI & VAD Handlers ===

    private void AccelToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.UseGpuAcceleration = UseGpuCheck.IsChecked == true;
        _settingsService.Save();
        _ = Task.Run(() => _whisperService.EnsureModelLoadedAsync(s.ModelTier, s.UseGpuAcceleration, s.TacticalVocabularyPrompt));
    }

    private void InterimToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.EnableLiveInterimPreview = InterimPreviewCheck.IsChecked == true;
        SyncPipelineVadSettings(s);
        _settingsService.Save();
    }

    private void ModelTierCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.ModelTier = (WhisperModelTier)Math.Clamp(ModelTierCombo.SelectedIndex, 0, 3);
        _settingsService.Save();
        _ = Task.Run(() => _whisperService.EnsureModelLoadedAsync(s.ModelTier, s.UseGpuAcceleration, s.TacticalVocabularyPrompt));
    }

    private void ReloadModelBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;
        _ = Task.Run(() => _whisperService.EnsureModelLoadedAsync(s.ModelTier, s.UseGpuAcceleration, s.TacticalVocabularyPrompt));
    }

    private void VadParams_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.VadThresholdDb = VadThresholdSlider.Value;
        s.SilenceSplitMs = (int)Math.Round(SilenceSplitSlider.Value);
        s.MaxSegmentSeconds = (int)Math.Round(MaxChunkSlider.Value);

        SyncPipelineVadSettings(s);
        UpdateSliderLabels(s);
        _settingsService.Save();
    }

    private void SyncPipelineVadSettings(AppSettings s)
    {
        _primaryPipeline.VadThresholdDb = s.VadThresholdDb;
        _primaryPipeline.SilenceSplitMs = s.SilenceSplitMs;
        _primaryPipeline.MaxSegmentSeconds = s.MaxSegmentSeconds;
        _primaryPipeline.EnableLiveInterimPreview = s.EnableLiveInterimPreview;

        _secondaryPipeline.VadThresholdDb = s.VadThresholdDb;
        _secondaryPipeline.SilenceSplitMs = s.SilenceSplitMs;
        _secondaryPipeline.MaxSegmentSeconds = s.MaxSegmentSeconds;
        _secondaryPipeline.EnableLiveInterimPreview = s.EnableSecondaryTranscription && s.EnableLiveInterimPreview;
    }

    private void SaveVocabBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;
        s.PriorityKeywords = PriorityKeywordsBox.Text
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(k => k.Trim())
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        s.TacticalVocabularyPrompt = VocabPromptBox.Text.Trim();
        _settingsService.Save();

        _ = Task.Run(() => _whisperService.EnsureModelLoadedAsync(s.ModelTier, s.UseGpuAcceleration, s.TacticalVocabularyPrompt));
        EngineFooterStatus.Text = $"Saved {s.PriorityKeywords.Count} priority keywords & updated Star Citizen vocabulary prompt.";
    }

    // === Tab 4: Caller ID & Squad Roster Handlers ===

    private void DiscordIpcCredentials_Changed(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        var s = _settingsService.Current;
        s.DiscordClientId = DiscordClientIdInput.Text.Trim();
        s.DiscordRedirectUri = string.IsNullOrWhiteSpace(DiscordRedirectUriInput.Text)
            ? "http://127.0.0.1/callback"
            : DiscordRedirectUriInput.Text.Trim();
        s.DiscordClientSecret = DiscordClientSecretInput.Text.Trim();
        _settingsService.Save();
    }

    private async void ConnectDiscordIpcBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;
        s.DiscordClientId = DiscordClientIdInput.Text.Trim();
        s.DiscordRedirectUri = string.IsNullOrWhiteSpace(DiscordRedirectUriInput.Text)
            ? "http://127.0.0.1/callback"
            : DiscordRedirectUriInput.Text.Trim();
        s.DiscordClientSecret = DiscordClientSecretInput.Text.Trim();
        _settingsService.Save();

        if (string.IsNullOrWhiteSpace(s.DiscordClientId))
        {
            IpcSetupPanel.Visibility = Visibility.Visible;
            DiscordClientIdInput.Focus();
            DiscordIpcStatusText.Text = "Paste your Discord Application Client ID below first, then click Connect!";
            return;
        }

        ConnectDiscordIpcBtn.IsEnabled = false;
        try
        {
            await _discordIpc.ConnectInteractiveAsync(s.DiscordClientId, s.DiscordRedirectUri, s.DiscordClientSecret);
        }
        finally
        {
            ConnectDiscordIpcBtn.IsEnabled = true;
        }
    }

    private void ToggleIpcSetupBtn_Click(object sender, RoutedEventArgs e)
    {
        IpcSetupPanel.Visibility = IpcSetupPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void DisconnectDiscordIpcBtn_Click(object sender, RoutedEventArgs e) =>
        _discordIpc.Disconnect(clearSavedToken: false);

    private async void ReauthDiscordScopesBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = _settingsService.Current;
        s.DiscordClientId = DiscordClientIdInput.Text.Trim();
        s.DiscordRedirectUri = string.IsNullOrWhiteSpace(DiscordRedirectUriInput.Text)
            ? "http://127.0.0.1/callback"
            : DiscordRedirectUriInput.Text.Trim();
        s.DiscordClientSecret = DiscordClientSecretInput.Text.Trim();
        _settingsService.Save();

        if (string.IsNullOrWhiteSpace(s.DiscordClientId))
        {
            IpcSetupPanel.Visibility = Visibility.Visible;
            DiscordClientIdInput.Focus();
            DiscordIpcStatusText.Text = "Paste your Discord Application Client ID below first, then click Refresh Scopes.";
            return;
        }

        ReauthDiscordScopesBtn.IsEnabled = false;
        ConnectDiscordIpcBtn.IsEnabled = false;
        try
        {
            await _discordIpc.ConnectInteractiveAsync(
                s.DiscordClientId,
                s.DiscordRedirectUri,
                s.DiscordClientSecret,
                forceReauth: true);
        }
        finally
        {
            ReauthDiscordScopesBtn.IsEnabled = true;
            ConnectDiscordIpcBtn.IsEnabled = true;
        }
    }

    private void OpenDiscordDevPortalBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://discord.com/developers/applications",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void AddRosterCallsignInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            AddRosterCallsignBtn_Click(sender, e);
    }

    private void AddRosterCallsignBtn_Click(object sender, RoutedEventArgs e)
    {
        string raw = AddRosterCallsignInput.Text.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            RosterStatusText.Text = "Type a callsign first (e.g. SOPR, Señorman).";
            return;
        }

        bool cmd = AddRosterCmdCheck.IsChecked == true;
        var (_, statusMsg) = _squadRoster.AddOrUpdateMember(raw, cmd);
        AddRosterCallsignInput.Clear();
        AddRosterCmdCheck.IsChecked = false;
        RosterStatusText.Text = statusMsg;
    }

    private void AltAliasInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            LinkAltAliasBtn_Click(sender, e);
    }

    private void LinkAltAliasBtn_Click(object sender, RoutedEventArgs e)
    {
        if (RosterProfilesList.SelectedItem is not SquadMember selected)
        {
            RosterStatusText.Text = "Select a squadmate in the roster list first.";
            return;
        }

        string alias = AltAliasInput.Text.Trim();
        if (string.IsNullOrEmpty(alias))
        {
            RosterStatusText.Text = "Type an alternate name first.";
            return;
        }

        RosterStatusText.Text = _squadRoster.AddAlias(selected.Callsign, alias);
        AltAliasInput.Clear();
    }

    private void ProfilePriorityCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: SquadMember member } cb)
        {
            _squadRoster.ToggleCommandPriority(member.Id, cb.IsChecked == true);
        }
    }

    private void DeleteProfileBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SquadMember member })
        {
            _squadRoster.DeleteMember(member.Id);
        }
    }

    private bool _shutdownCompleted;
    private bool _shutdownInProgress;

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_shutdownCompleted)
        {
            base.OnClosing(e);
            return;
        }

        // Hide all windows immediately (0ms perceived close, no black frame) while asynchronously
        // awaiting WhisperProcessor.DisposeAsync() so active GPU inference finishes without throwing.
        e.Cancel = true;
        if (_shutdownInProgress)
            return;
        _shutdownInProgress = true;

        try { Hide(); } catch { }
        try { _secondaryOverlayWindow?.Close(); } catch { }
        try { _overlayWindow?.Close(); } catch { }

        try { _watchdogTimer?.Stop(); } catch { }
        try { _hotkeyManager.Dispose(); } catch { }
        try { _primaryPipeline.Dispose(); } catch { }
        try { _secondaryPipeline.Dispose(); } catch { }

        if (_settingsService.Current.RestoreAudioBalanceOnExit)
        {
            try { _panService.RestoreAllTouchedSessions(); } catch { }
        }

        try { _xeneonBridge.Dispose(); } catch { }
        try { _discordIpc.Dispose(); } catch { }
        try { _srsTelemetry.Dispose(); } catch { }

        try
        {
            await _whisperService.DisposeAsync();
        }
        catch { }

        _shutdownCompleted = true;
        try
        {
            Application.Current?.Shutdown();
        }
        catch
        {
            Close();
        }
    }
}
