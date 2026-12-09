using System;
using System.Collections.Generic;

namespace ChaffSplitter.Models;

public sealed class DiscordVoiceMember
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string AvatarHash { get; set; } = string.Empty;
    public bool IsSelf { get; set; }
    public bool IsMuted { get; set; }
    public bool IsDeafened { get; set; }
    public bool IsSelfMuted { get; set; }
    public bool IsSelfDeafened { get; set; }
    public bool IsSuppressed { get; set; }
    public bool IsSpeaking { get; set; }
    public double Volume { get; set; } = 100.0;
    public DateTime? LastSpokeUtc { get; set; }

    public DiscordVoiceMember Clone() => new()
    {
        UserId = UserId,
        DisplayName = DisplayName,
        Username = Username,
        AvatarHash = AvatarHash,
        IsSelf = IsSelf,
        IsMuted = IsMuted,
        IsDeafened = IsDeafened,
        IsSelfMuted = IsSelfMuted,
        IsSelfDeafened = IsSelfDeafened,
        IsSuppressed = IsSuppressed,
        IsSpeaking = IsSpeaking,
        Volume = Volume,
        LastSpokeUtc = LastSpokeUtc
    };
}

public sealed class DiscordVoiceSettings
{
    public bool Mute { get; set; }
    public bool Deaf { get; set; }
    public string ModeType { get; set; } = "VOICE_ACTIVITY";
    public double InputVolume { get; set; } = 100.0;
    public double OutputVolume { get; set; } = 100.0;
    public bool NoiseSuppression { get; set; }
    public bool EchoCancellation { get; set; }

    public DiscordVoiceSettings Clone() => new()
    {
        Mute = Mute,
        Deaf = Deaf,
        ModeType = ModeType,
        InputVolume = InputVolume,
        OutputVolume = OutputVolume,
        NoiseSuppression = NoiseSuppression,
        EchoCancellation = EchoCancellation
    };
}

public sealed class DiscordGuildInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string IconHash { get; set; } = string.Empty;
}

public sealed class DiscordChannelInfo
{
    public string Id { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Type { get; set; }
    public int Position { get; set; }
    public string Topic { get; set; } = string.Empty;
    public bool IsText => Type is 0 or 5;
    public bool IsVoice => Type is 2 or 13;
}

public sealed class DiscordTextMessage
{
    public string Id { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string AuthorId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string AuthorColorHex { get; set; } = string.Empty;
    public string AvatarHash { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EditedTimestampUtc { get; set; }
    public string AttachmentSummary { get; set; } = string.Empty;
    public string EmbedSummary { get; set; } = string.Empty;
    public string ReplyToAuthor { get; set; } = string.Empty;
    public string ReplyToSnippet { get; set; } = string.Empty;
    public bool IsBot { get; set; }
    public bool IsPinned { get; set; }

    public DiscordTextMessage Clone() => new()
    {
        Id = Id,
        ChannelId = ChannelId,
        AuthorId = AuthorId,
        AuthorName = AuthorName,
        AuthorColorHex = AuthorColorHex,
        AvatarHash = AvatarHash,
        Content = Content,
        TimestampUtc = TimestampUtc,
        EditedTimestampUtc = EditedTimestampUtc,
        AttachmentSummary = AttachmentSummary,
        EmbedSummary = EmbedSummary,
        ReplyToAuthor = ReplyToAuthor,
        ReplyToSnippet = ReplyToSnippet,
        IsBot = IsBot,
        IsPinned = IsPinned
    };
}

public sealed class DiscordVoiceChannelSnapshot
{
    public bool InChannel { get; set; }
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public List<DiscordVoiceMember> Members { get; set; } = new();
    public DiscordVoiceSettings VoiceSettings { get; set; } = new();
}

public sealed class DiscordTextChannelSnapshot
{
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public bool CanReadMessages { get; set; }
    public string Error { get; set; } = string.Empty;
    public List<DiscordTextMessage> Messages { get; set; } = new();
}
