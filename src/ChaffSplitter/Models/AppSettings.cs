using System;
using System.Collections.Generic;

namespace ChaffSplitter.Models;

public enum EarCupMode
{
    LeftOnly = 0,
    Both = 1,
    RightOnly = 2
}

public enum WhisperModelTier
{
    TinyEn = 0,
    BaseEn = 1,
    SmallEn = 2,
    LargeV3Turbo = 3
}

public enum HudSplitMode
{
    Unified = 0,
    ChannelSrsVsDiscord = 1,
    PriorityCmdVsGeneral = 2,
    SrsPrimaryRadioVsOtherNets = 3
}

public enum HudSplitLayout
{
    StackedTopBottom = 0,
    SideBySideLeftRight = 1,
    PopoutSecondBox = 2
}

public class AppSettings
{
    public int SchemaVersion { get; set; } = 6;

    // Primary Channel (SRS + Native Localhost UDP Telemetry)
    public string PrimaryProcessPattern { get; set; } = "SR-ClientRadio";
    public bool AutoAttachPrimary { get; set; } = true;
    public bool EnableSrsNativeTelemetry { get; set; } = true;
    public bool ShowSrsRadioChannelOnHud { get; set; } = true;
    public EarCupMode PrimaryEarCup { get; set; } = EarCupMode.Both;
    public float PrimaryMasterVolume { get; set; } = 1.0f;

    // Secondary Channel (Discord / Multichannel)
    public bool EnableSecondaryTranscription { get; set; } = false;
    public string SecondaryProcessPattern { get; set; } = "Discord";
    public EarCupMode SecondaryEarCup { get; set; } = EarCupMode.Both;
    public float SecondaryMasterVolume { get; set; } = 1.0f;
    public bool RestoreAudioBalanceOnExit { get; set; } = true;

    public const string DefaultDiscordClientId = "1578344198728454184";

    // Discord Local IPC Credentials (Optional — for [DISC] Caller ID)
    public string DiscordClientId { get; set; } = DefaultDiscordClientId;
    public string DiscordRedirectUri { get; set; } = "http://127.0.0.1/callback";
    public string DiscordClientSecret { get; set; } = string.Empty;

    // Corsair Xeneon Edge Local Companion Bridge (127.0.0.1:7845)
    public bool EnableXeneonBridge { get; set; } = true;
    public int XeneonBridgePort { get; set; } = 7845;
    public string LastXeneonTextGuildId { get; set; } = string.Empty;
    public string LastXeneonTextChannelId { get; set; } = string.Empty;

    // Overlay Window Geometry & Behavior
    public double OverlayLeft { get; set; } = 40;
    public double OverlayTop { get; set; } = 120;
    public double OverlayWidth { get; set; } = 480;
    public double OverlayHeight { get; set; } = 320;
    public bool OverlayVisible { get; set; } = true;
    public bool OverlayClickThrough { get; set; } = false;
    public int MaxMessages { get; set; } = 40;
    public int AutoFadeSeconds { get; set; } = 45; // 0 = never fade when locked
    public bool ShowTimestamps { get; set; } = true;
    public bool ShowChannelBadges { get; set; } = true;
    public double OverlayFontSize { get; set; } = 15.0;
    public bool EnableTextDropShadow { get; set; } = true;

    // Split Chat HUD Mode & Secondary Pop-out Geometry
    public HudSplitMode SplitMode { get; set; } = HudSplitMode.Unified;
    public HudSplitLayout SplitLayout { get; set; } = HudSplitLayout.StackedTopBottom;
    public double SplitRatio { get; set; } = 0.45;
    public bool SecondaryOverlayPositioned { get; set; } = false;
    public double SecondaryOverlayLeft { get; set; } = 540;
    public double SecondaryOverlayTop { get; set; } = 120;
    public double SecondaryOverlayWidth { get; set; } = 460;
    public double SecondaryOverlayHeight { get; set; } = 280;

    // Colors (Hex RGB "#RRGGBB") + Separate Alpha/Opacity (0.0 - 1.0)
    public string BoxBackgroundColorHex { get; set; } = "#09111A";
    public double BoxBackgroundOpacity { get; set; } = 0.68;

    public string BoxBorderColorHex { get; set; } = "#22B8CF";
    public double BoxBorderOpacity { get; set; } = 0.45;

    public string SrsTextColorHex { get; set; } = "#E6FCF5";
    public double SrsTextOpacity { get; set; } = 0.98;
    public string SrsBadgeColorHex { get; set; } = "#15AABF";

    public string SecondaryTextColorHex { get; set; } = "#D0BFFF";
    public double SecondaryTextOpacity { get; set; } = 0.92;
    public string SecondaryBadgeColorHex { get; set; } = "#7950F2";

    public string PriorityAlertColorHex { get; set; } = "#FF922B";

    // Transcription, GPU Acceleration & VAD
    public WhisperModelTier ModelTier { get; set; } = WhisperModelTier.SmallEn;
    public bool UseGpuAcceleration { get; set; } = true;
    public bool EnableLiveInterimPreview { get; set; } = true;
    public double VadThresholdDb { get; set; } = -38.0; // RMS dBFS threshold
    public int SilenceSplitMs { get; set; } = 420;
    public int MaxSegmentSeconds { get; set; } = 6;

    // Star Citizen Tactical Context & Priority Keywords
    public string TacticalVocabularyPrompt { get; set; } =
        "Star Citizen SRS fleet comms. Quantum drive, QT, OM-1, OM-2, OM-3, OM-4, OM-5, OM-6, " +
        "Nav mode, SCM, bogey, bandit, tally, visual, splash, chaff, flare, shields down, " +
        "torpedo, missile, interdicted, Mantis, Polaris, Idris, Hammerhead, Perseus, Redeemer, " +
        "Gladius, F7A Hornet, F8C, Cutlass, Medbed, medpen, backspace, break break, copy, wilco, say again.";

    public List<string> PriorityKeywords { get; set; } = new()
    {
        "BREAK",
        "CONTACT",
        "BOGEY",
        "BANDIT",
        "TORP",
        "TORPEDO",
        "MISSILE",
        "INTERDICT",
        "MANTIS",
        "QUANTUM",
        "SHIELDS DOWN",
        "BOARDING",
        "MED",
        "DOWN",
        "ALL CALL",
        "COMMAND",
        "TALLY"
    };
}
