using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ChaffSplitter.Models;

namespace ChaffSplitter.Services;

public readonly record struct DiscordIpcAttribution(
    string? DiscordUserId,
    string? DisplayName,
    string? OverlapSummary,
    bool IsPureSolo);

internal sealed class StoredDiscordToken
{
    public string ClientId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime ExpiresAtUtc { get; set; }
    public List<string> Scopes { get; set; } = new();
}

/// <summary>
/// Native Discord Local IPC client over \\.\pipe\discord-ipc-0..9 (0.0% polling CPU, works minimized!).
/// Uses OAuth2 PKCE (S256) with token refresh and tracks exact mixer-level SPEAKING_START / SPEAKING_STOP
/// intervals keyed by immutable Discord Snowflake UserId, plus live voice channel state, touch mute/deafen
/// controls, and live monitored text channel messages for the Corsair Xeneon Edge companion bridge.
/// </summary>
public sealed class DiscordIpcSpeakerService : IDisposable
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;
    private const int OpPing = 3;
    private const int OpPong = 4;
    private const int MaxStoredTextMessages = 80;

    private static readonly string[] ChannelScopedEvents =
    {
        "VOICE_STATE_CREATE",
        "VOICE_STATE_UPDATE",
        "VOICE_STATE_DELETE",
        "SPEAKING_START",
        "SPEAKING_STOP"
    };

    private static readonly string[] TextChannelScopedEvents =
    {
        "MESSAGE_CREATE",
        "MESSAGE_UPDATE",
        "MESSAGE_DELETE"
    };

    private static readonly string[][] ScopeFallbackTiers =
    {
        new[] { "rpc", "rpc.voice.read", "rpc.voice.write", "messages.read" },
        new[] { "rpc", "rpc.voice.read", "rpc.voice.write" },
        new[] { "rpc", "rpc.voice.read", "messages.read" },
        new[] { "rpc", "rpc.voice.read" }
    };

    private static readonly Regex CustomEmojiRegex = new(@"<a?:([a-zA-Z0-9_]{1,64}):\d+>", RegexOptions.Compiled);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed class SpeakingInterval
    {
        public required string UserId { get; init; }
        public required DateTime StartUtc { get; init; }
        public DateTime? EndUtc { get; set; }
    }

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRpc = new();
    private readonly ConcurrentDictionary<string, string> _channelMembers = new(); // userId -> cleanDisplayName
    private readonly ConcurrentDictionary<string, DiscordVoiceMember> _voiceMembers = new();
    private readonly ConcurrentDictionary<string, DiscordGuildInfo> _guildsCache = new();

    private readonly object _ledgerLock = new();
    private readonly List<SpeakingInterval> _intervals = new();

    private readonly object _voiceSettingsLock = new();
    private DiscordVoiceSettings _voiceSettings = new();

    private readonly object _textLock = new();
    private readonly List<DiscordTextMessage> _textMessages = new();
    private string? _monitoredTextChannelId;
    private string _monitoredTextChannelName = string.Empty;
    private string _monitoredTextGuildId = string.Empty;
    private string _monitoredTextGuildName = string.Empty;
    private string _monitoredTextTopic = string.Empty;
    private string _monitoredTextError = string.Empty;
    private string _desiredTextGuildId = string.Empty;
    private string _desiredTextChannelId = string.Empty;

    private readonly object _scopesLock = new();
    private List<string> _grantedScopes = new();

    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private CancellationTokenSource? _supervisorCts;
    private TaskCompletionSource<bool>? _readyTcs;

    private string? _subscribedChannelId;
    private string _subscribedChannelName = string.Empty;
    private string _subscribedGuildId = string.Empty;
    private string _authenticatedUserId = string.Empty;
    private string _authenticatedUsername = string.Empty;
    private string _authenticatedAvatarHash = string.Empty;
    private volatile bool _isConnectedAndAuthed;
    private volatile bool _disposed;

    public static string TokenFilePath => Path.Combine(SettingsService.AppDataFolder, "discord_ipc_token.json");

    public bool IsConnected => _isConnectedAndAuthed;
    public string StatusText { get; private set; } = "Discord IPC ready — click '⚡ Connect Discord IPC' to authorize";
    public string AuthenticatedUserId => _authenticatedUserId;
    public string AuthenticatedUsername => _authenticatedUsername;
    public string AuthenticatedAvatarHash => _authenticatedAvatarHash;

    public IReadOnlyList<string> GrantedScopes
    {
        get
        {
            lock (_scopesLock)
                return _grantedScopes.ToList();
        }
    }

    public bool CanWriteVoice
    {
        get
        {
            lock (_scopesLock)
                return _grantedScopes.Any(s => string.Equals(s, "rpc.voice.write", StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool CanReadMessages
    {
        get
        {
            lock (_scopesLock)
                return _grantedScopes.Any(s => string.Equals(s, "messages.read", StringComparison.OrdinalIgnoreCase));
        }
    }

    public Func<(string ClientId, string RedirectUri, string ClientSecret)> CredentialsProvider { get; set; } =
        () => (string.Empty, "http://127.0.0.1/callback", string.Empty);

    public Func<(string GuildId, string ChannelId)>? InitialTextChannelProvider { get; set; }

    public event Action<string, bool>? StatusChanged; // (statusText, isConnected)
    public event Action<string, string>? LiveSpeakerStarted; // (discordUserId, displayName)
    public event Action? VoiceStateChanged;
    public event Action? TextChannelChanged;
    public event Action<DiscordTextMessage>? TextMessageUpserted;
    public event Action<string, string>? TextMessageDeleted; // (channelId, messageId)

    public void StartBackgroundSupervisor()
    {
        if (_supervisorCts != null)
            return;

        _supervisorCts = new CancellationTokenSource();
        var token = _supervisorCts.Token;
        _ = Task.Run(() => SupervisorLoopAsync(token), token);
    }

    private async Task SupervisorLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_disposed)
        {
            try
            {
                if (!_isConnectedAndAuthed)
                {
                    var (clientId, redirectUri, secret) = CredentialsProvider();
                    var saved = LoadSavedToken();
                    string effectiveClientId = !string.IsNullOrWhiteSpace(clientId)
                        ? clientId.Trim()
                        : (saved?.ClientId ?? string.Empty);

                    if (!string.IsNullOrWhiteSpace(effectiveClientId) &&
                        saved != null &&
                        string.Equals(saved.ClientId, effectiveClientId, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(saved.AccessToken) &&
                        IsAnyDiscordPipeAvailable())
                    {
                        await TrySilentConnectWithSavedTokenAsync(effectiveClientId, redirectUri, secret, saved, token).ConfigureAwait(false);
                    }
                }
            }
            catch { }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool IsAnyDiscordPipeAvailable()
    {
        try
        {
            for (int i = 0; i <= 3; i++)
            {
                if (File.Exists($@"\\.\pipe\discord-ipc-{i}"))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<bool> ConnectInteractiveAsync(
        string clientId,
        string redirectUri,
        string clientSecret = "",
        CancellationToken externalToken = default,
        bool forceReauth = false)
    {
        clientId = clientId.Trim();
        if (string.IsNullOrEmpty(clientId))
        {
            SetStatus("Enter your Discord Application Client ID first (see Client ID setup box).", false);
            return false;
        }

        await _connectLock.WaitAsync(externalToken).ConfigureAwait(false);
        try
        {
            ClosePipeInternal();
            SetStatus("Connecting to local Discord pipe (discord-ipc-0)…", false);

            if (!await OpenPipeAndHandshakeAsync(clientId, externalToken).ConfigureAwait(false))
                return false;

            // Check if we already have a valid saved token for this ClientId first (unless upgrading scopes)
            var saved = forceReauth ? null : LoadSavedToken();
            if (saved != null &&
                string.Equals(saved.ClientId, clientId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(saved.AccessToken))
            {
                string? tokenToTry = saved.AccessToken;
                if (saved.ExpiresAtUtc <= DateTime.UtcNow.AddHours(6) && !string.IsNullOrWhiteSpace(saved.RefreshToken))
                {
                    var refreshed = await TryRefreshTokenAsync(clientId, clientSecret, saved.RefreshToken, saved.Scopes, externalToken).ConfigureAwait(false);
                    if (refreshed != null)
                        tokenToTry = refreshed.AccessToken;
                }

                if (await TryAuthenticateAndSubscribeAsync(tokenToTry!, externalToken).ConfigureAwait(false))
                    return true;
            }

            // Full 1-Click PKCE S256 Authorization inside Discord Desktop Client with graceful scope fallback
            SetStatus("Waiting for 1-click 'Authorize' approval inside your Discord app…", false);
            string? code = null;
            string? verifier = null;
            string[]? authorizedScopes = null;
            string? lastAuthErr = null;

            foreach (var scopeTier in ScopeFallbackTiers)
            {
                var (v, challenge) = GeneratePkcePair();
                var authArgs = new Dictionary<string, object?>
                {
                    ["client_id"] = clientId,
                    ["scopes"] = scopeTier,
                    ["response_type"] = "code",
                    ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256"
                };

                JsonElement authResp = await SendRpcCommandAsync("AUTHORIZE", authArgs, TimeSpan.FromSeconds(90), externalToken).ConfigureAwait(false);
                if (TryGetRpcErrorMessage(authResp, out string? authErr))
                {
                    lastAuthErr = authErr;
                    if (IsScopeRejectedError(authErr))
                    {
                        SetStatus($"Scope tier unavailable ({string.Join(", ", scopeTier)}) — retrying fallback scopes…", false);
                        continue;
                    }

                    SetStatus($"Discord Authorize declined/failed: {authErr}", false);
                    ClosePipeInternal();
                    return false;
                }

                if (authResp.TryGetProperty("data", out var dataEl) &&
                    dataEl.TryGetProperty("code", out var codeEl) &&
                    !string.IsNullOrWhiteSpace(codeEl.GetString()))
                {
                    code = codeEl.GetString()!;
                    verifier = v;
                    authorizedScopes = scopeTier;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(verifier))
            {
                SetStatus($"Discord Authorize did not return an authorization code. {(lastAuthErr ?? string.Empty)}".Trim(), false);
                ClosePipeInternal();
                return false;
            }

            SetStatus("Exchanging PKCE code for token…", false);

            var tokenRecord = await ExchangeCodeForTokenAsync(
                clientId,
                code,
                verifier,
                redirectUri,
                clientSecret,
                authorizedScopes ?? Array.Empty<string>(),
                externalToken).ConfigureAwait(false);

            if (tokenRecord == null)
            {
                ClosePipeInternal();
                return false;
            }

            SaveToken(tokenRecord);

            if (!await TryAuthenticateAndSubscribeAsync(tokenRecord.AccessToken, externalToken).ConfigureAwait(false))
            {
                ClosePipeInternal();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Discord IPC error: {ex.Message}", false);
            ClosePipeInternal();
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private static bool IsScopeRejectedError(string? err)
    {
        if (string.IsNullOrWhiteSpace(err))
            return false;

        return err.Contains("scope", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("not allowed", StringComparison.OrdinalIgnoreCase) ||
               err.Contains("whitelist", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> TrySilentConnectWithSavedTokenAsync(
        string clientId,
        string redirectUri,
        string clientSecret,
        StoredDiscordToken saved,
        CancellationToken token)
    {
        if (!await _connectLock.WaitAsync(0, token).ConfigureAwait(false))
            return false;

        try
        {
            if (_isConnectedAndAuthed)
                return true;

            ClosePipeInternal();
            if (!await OpenPipeAndHandshakeAsync(clientId, token, quietErrors: true).ConfigureAwait(false))
                return false;

            string accessToken = saved.AccessToken;
            if (saved.ExpiresAtUtc <= DateTime.UtcNow.AddHours(12) && !string.IsNullOrWhiteSpace(saved.RefreshToken))
            {
                var refreshed = await TryRefreshTokenAsync(clientId, clientSecret, saved.RefreshToken, saved.Scopes, token).ConfigureAwait(false);
                if (refreshed != null)
                {
                    SaveToken(refreshed);
                    accessToken = refreshed.AccessToken;
                }
            }

            if (await TryAuthenticateAndSubscribeAsync(accessToken, token).ConfigureAwait(false))
                return true;

            // One retry via refresh_token if access_token was revoked/expired early
            if (!string.IsNullOrWhiteSpace(saved.RefreshToken))
            {
                var refreshed = await TryRefreshTokenAsync(clientId, clientSecret, saved.RefreshToken, saved.Scopes, token).ConfigureAwait(false);
                if (refreshed != null)
                {
                    SaveToken(refreshed);
                    if (await TryAuthenticateAndSubscribeAsync(refreshed.AccessToken, token).ConfigureAwait(false))
                        return true;
                }
            }

            ClosePipeInternal();
            return false;
        }
        catch
        {
            ClosePipeInternal();
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public void Disconnect(bool clearSavedToken = false)
    {
        if (clearSavedToken)
        {
            try { if (File.Exists(TokenFilePath)) File.Delete(TokenFilePath); } catch { }
        }
        ClosePipeInternal();
        SetStatus("Discord IPC disconnected.", false);
        VoiceStateChanged?.Invoke();
        TextChannelChanged?.Invoke();
    }

    public DiscordVoiceChannelSnapshot GetVoiceSnapshot()
    {
        DiscordVoiceSettings vs;
        lock (_voiceSettingsLock)
            vs = _voiceSettings.Clone();

        string guildName = string.Empty;
        if (!string.IsNullOrEmpty(_subscribedGuildId) && _guildsCache.TryGetValue(_subscribedGuildId, out var g))
            guildName = g.Name;

        var members = _voiceMembers.Values
            .Select(m => m.Clone())
            .OrderByDescending(m => m.IsSpeaking)
            .ThenByDescending(m => m.IsSelf)
            .ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new DiscordVoiceChannelSnapshot
        {
            InChannel = !string.IsNullOrEmpty(_subscribedChannelId),
            ChannelId = _subscribedChannelId ?? string.Empty,
            ChannelName = _subscribedChannelName,
            GuildId = _subscribedGuildId,
            GuildName = guildName,
            Members = members,
            VoiceSettings = vs
        };
    }

    public DiscordTextChannelSnapshot GetTextSnapshot()
    {
        lock (_textLock)
        {
            string guildName = _monitoredTextGuildName;
            if (string.IsNullOrEmpty(guildName) &&
                !string.IsNullOrEmpty(_monitoredTextGuildId) &&
                _guildsCache.TryGetValue(_monitoredTextGuildId, out var g))
            {
                guildName = g.Name;
            }

            return new DiscordTextChannelSnapshot
            {
                GuildId = _monitoredTextGuildId,
                GuildName = guildName,
                ChannelId = _monitoredTextChannelId ?? string.Empty,
                ChannelName = _monitoredTextChannelName,
                Topic = _monitoredTextTopic,
                CanReadMessages = CanReadMessages,
                Error = _monitoredTextError,
                Messages = _textMessages.Select(m => m.Clone()).ToList()
            };
        }
    }

    public async Task<List<DiscordGuildInfo>> GetGuildsAsync(CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed)
            return _guildsCache.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

        try
        {
            var resp = await SendRpcCommandAsync(
                "GET_GUILDS",
                new Dictionary<string, object?>(),
                TimeSpan.FromSeconds(6),
                token).ConfigureAwait(false);

            if (TryGetRpcErrorMessage(resp, out _))
                return _guildsCache.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();

            var list = new List<DiscordGuildInfo>();
            if (resp.TryGetProperty("data", out var data) &&
                data.TryGetProperty("guilds", out var guildsEl) &&
                guildsEl.ValueKind == JsonValueKind.Array)
            {
                _guildsCache.Clear();
                foreach (var gEl in guildsEl.EnumerateArray())
                {
                    string id = GetStringProp(gEl, "id");
                    string name = GetStringProp(gEl, "name");
                    string icon = GetStringProp(gEl, "icon_url");
                    if (string.IsNullOrEmpty(id))
                        continue;

                    var info = new DiscordGuildInfo { Id = id, Name = name, IconHash = icon };
                    _guildsCache[id] = info;
                    list.Add(info);
                }
            }

            return list.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch
        {
            return _guildsCache.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public async Task<List<DiscordChannelInfo>> GetGuildChannelsAsync(string guildId, CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed || string.IsNullOrWhiteSpace(guildId))
            return new List<DiscordChannelInfo>();

        try
        {
            var resp = await SendRpcCommandAsync(
                "GET_CHANNELS",
                new Dictionary<string, object?> { ["guild_id"] = guildId.Trim() },
                TimeSpan.FromSeconds(6),
                token).ConfigureAwait(false);

            if (TryGetRpcErrorMessage(resp, out _))
                return new List<DiscordChannelInfo>();

            var list = new List<DiscordChannelInfo>();
            if (resp.TryGetProperty("data", out var data) &&
                data.TryGetProperty("channels", out var chEl) &&
                chEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cEl in chEl.EnumerateArray())
                {
                    string id = GetStringProp(cEl, "id");
                    if (string.IsNullOrEmpty(id))
                        continue;

                    int type = cEl.TryGetProperty("type", out var tEl) && tEl.TryGetInt32(out int tv) ? tv : 0;
                    int pos = cEl.TryGetProperty("position", out var pEl) && pEl.TryGetInt32(out int pv) ? pv : 0;
                    list.Add(new DiscordChannelInfo
                    {
                        Id = id,
                        GuildId = guildId.Trim(),
                        Name = GetStringProp(cEl, "name"),
                        Type = type,
                        Position = pos,
                        Topic = GetStringProp(cEl, "topic")
                    });
                }
            }

            return list
                .Where(c => c.IsText || c.IsVoice)
                .OrderBy(c => c.Position)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<DiscordChannelInfo>();
        }
    }

    public async Task<(bool Ok, string? Error, DiscordTextChannelSnapshot Snapshot)> SelectTextChannelAsync(
        string channelId,
        string? guildId = null,
        CancellationToken token = default)
    {
        channelId = channelId?.Trim() ?? string.Empty;
        guildId = guildId?.Trim() ?? string.Empty;

        _desiredTextChannelId = channelId;
        if (!string.IsNullOrEmpty(guildId))
            _desiredTextGuildId = guildId;

        if (!_isConnectedAndAuthed)
        {
            return (false, "Discord IPC is not connected.", GetTextSnapshot());
        }

        if (string.IsNullOrEmpty(channelId))
        {
            await UnsubscribeMonitoredTextChannelAsync(token).ConfigureAwait(false);
            lock (_textLock)
            {
                _monitoredTextChannelId = null;
                _monitoredTextChannelName = string.Empty;
                _monitoredTextGuildId = string.Empty;
                _monitoredTextGuildName = string.Empty;
                _monitoredTextTopic = string.Empty;
                _monitoredTextError = string.Empty;
                _textMessages.Clear();
            }
            TextChannelChanged?.Invoke();
            return (true, null, GetTextSnapshot());
        }

        await UnsubscribeMonitoredTextChannelAsync(token).ConfigureAwait(false);

        try
        {
            var resp = await SendRpcCommandAsync(
                "GET_CHANNEL",
                new Dictionary<string, object?> { ["channel_id"] = channelId },
                TimeSpan.FromSeconds(8),
                token).ConfigureAwait(false);

            if (TryGetRpcErrorMessage(resp, out string? err))
            {
                lock (_textLock)
                {
                    _monitoredTextChannelId = channelId;
                    _monitoredTextGuildId = guildId;
                    _monitoredTextError = err ?? "Unable to read channel messages.";
                    _textMessages.Clear();
                }
                TextChannelChanged?.Invoke();
                return (false, err, GetTextSnapshot());
            }

            string chanName = "channel";
            string resolvedGuildId = guildId;
            string topic = string.Empty;
            var parsedMessages = new List<DiscordTextMessage>();

            if (resp.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                chanName = GetStringProp(data, "name");
                if (string.IsNullOrWhiteSpace(chanName))
                    chanName = "channel";

                string gId = GetStringProp(data, "guild_id");
                if (!string.IsNullOrWhiteSpace(gId))
                    resolvedGuildId = gId;

                topic = GetStringProp(data, "topic");

                if (data.TryGetProperty("messages", out var msgsEl) && msgsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var mEl in msgsEl.EnumerateArray())
                    {
                        var parsed = ParseTextMessage(mEl, channelId);
                        if (parsed != null)
                            parsedMessages.Add(parsed);
                    }
                }
            }

            parsedMessages = parsedMessages
                .OrderBy(m => m.TimestampUtc)
                .TakeLast(MaxStoredTextMessages)
                .ToList();

            string guildName = string.Empty;
            if (!string.IsNullOrEmpty(resolvedGuildId) && _guildsCache.TryGetValue(resolvedGuildId, out var g))
                guildName = g.Name;

            lock (_textLock)
            {
                _monitoredTextChannelId = channelId;
                _monitoredTextChannelName = chanName;
                _monitoredTextGuildId = resolvedGuildId;
                _monitoredTextGuildName = guildName;
                _monitoredTextTopic = topic;
                _monitoredTextError = string.Empty;
                _textMessages.Clear();
                _textMessages.AddRange(parsedMessages);
            }

            foreach (var evt in TextChannelScopedEvents)
            {
                await SendSubscribeAsync(evt, channelId, subscribe: true, token).ConfigureAwait(false);
            }

            TextChannelChanged?.Invoke();
            return (true, null, GetTextSnapshot());
        }
        catch (Exception ex)
        {
            lock (_textLock)
            {
                _monitoredTextError = ex.Message;
            }
            TextChannelChanged?.Invoke();
            return (false, ex.Message, GetTextSnapshot());
        }
    }

    public async Task<bool> FocusTextChannelInDiscordAsync(string channelId, CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed || string.IsNullOrWhiteSpace(channelId))
            return false;

        try
        {
            var resp = await SendRpcCommandAsync(
                "SELECT_TEXT_CHANNEL",
                new Dictionary<string, object?> { ["channel_id"] = channelId.Trim() },
                TimeSpan.FromSeconds(5),
                token).ConfigureAwait(false);
            return !TryGetRpcErrorMessage(resp, out _);
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Ok, bool Mute, bool Deaf, string? Error)> SetVoiceMuteAsync(bool? mute, CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed)
            return (false, false, false, "Discord IPC is not connected.");

        bool curMute;
        bool curDeaf;
        lock (_voiceSettingsLock)
        {
            curMute = _voiceSettings.Mute;
            curDeaf = _voiceSettings.Deaf;
        }

        bool nextMute = mute ?? !curMute;
        var args = new Dictionary<string, object?> { ["mute"] = nextMute };
        if (!nextMute && curDeaf)
            args["deaf"] = false;

        return await SendSetVoiceSettingsAsync(args, token).ConfigureAwait(false);
    }

    public async Task<(bool Ok, bool Mute, bool Deaf, string? Error)> SetVoiceDeafenAsync(bool? deaf, CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed)
            return (false, false, false, "Discord IPC is not connected.");

        bool curDeaf;
        lock (_voiceSettingsLock)
            curDeaf = _voiceSettings.Deaf;

        bool nextDeaf = deaf ?? !curDeaf;
        var args = new Dictionary<string, object?> { ["deaf"] = nextDeaf };
        return await SendSetVoiceSettingsAsync(args, token).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string? Error)> SelectVoiceChannelAsync(string? channelId, CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed)
            return (false, "Discord IPC is not connected.");

        try
        {
            var args = new Dictionary<string, object?>
            {
                ["channel_id"] = string.IsNullOrWhiteSpace(channelId) ? null : channelId.Trim(),
                ["force"] = true
            };
            var resp = await SendRpcCommandAsync("SELECT_VOICE_CHANNEL", args, TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            if (TryGetRpcErrorMessage(resp, out string? err))
                return (false, err);

            await SyncSelectedVoiceChannelAsync(token).ConfigureAwait(false);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string? Error)> SetUserVoiceSettingsAsync(
        string userId,
        double? volume,
        bool? mute,
        CancellationToken token = default)
    {
        if (!_isConnectedAndAuthed || string.IsNullOrWhiteSpace(userId))
            return (false, "Discord IPC is not connected.");

        try
        {
            var args = new Dictionary<string, object?> { ["user_id"] = userId.Trim() };
            if (volume.HasValue)
                args["volume"] = Math.Clamp(volume.Value, 0.0, 200.0);
            if (mute.HasValue)
                args["mute"] = mute.Value;

            var resp = await SendRpcCommandAsync("SET_USER_VOICE_SETTINGS", args, TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            if (TryGetRpcErrorMessage(resp, out string? err))
                return (false, err);

            if (_voiceMembers.TryGetValue(userId.Trim(), out var m))
            {
                if (volume.HasValue) m.Volume = Math.Clamp(volume.Value, 0.0, 200.0);
                if (mute.HasValue) m.IsMuted = mute.Value;
                VoiceStateChanged?.Invoke();
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private async Task<(bool Ok, bool Mute, bool Deaf, string? Error)> SendSetVoiceSettingsAsync(
        Dictionary<string, object?> args,
        CancellationToken token)
    {
        try
        {
            var resp = await SendRpcCommandAsync("SET_VOICE_SETTINGS", args, TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            if (TryGetRpcErrorMessage(resp, out string? err))
            {
                lock (_voiceSettingsLock)
                    return (false, _voiceSettings.Mute, _voiceSettings.Deaf, err ?? "Missing 'rpc.voice.write' scope.");
            }

            if (resp.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                ApplyVoiceSettingsElement(data);
            }

            bool m;
            bool d;
            lock (_voiceSettingsLock)
            {
                m = _voiceSettings.Mute;
                d = _voiceSettings.Deaf;
            }
            VoiceStateChanged?.Invoke();
            return (true, m, d, null);
        }
        catch (Exception ex)
        {
            lock (_voiceSettingsLock)
                return (false, _voiceSettings.Mute, _voiceSettings.Deaf, ex.Message);
        }
    }

    private async Task UnsubscribeMonitoredTextChannelAsync(CancellationToken token)
    {
        string? prevId;
        lock (_textLock)
            prevId = _monitoredTextChannelId;

        if (string.IsNullOrEmpty(prevId) || !_isConnectedAndAuthed)
            return;

        foreach (var evt in TextChannelScopedEvents)
        {
            try { await SendSubscribeAsync(evt, prevId, subscribe: false, token).ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>
    /// Test helper to verify exact solo-interval ledger math without requiring a live Discord desktop pipe.
    /// </summary>
    public void LoadSyntheticLedgerForTest(
        IReadOnlyDictionary<string, string> members,
        IEnumerable<(string UserId, DateTime StartUtc, DateTime? EndUtc)> intervals)
    {
        _channelMembers.Clear();
        _voiceMembers.Clear();
        foreach (var kv in members)
        {
            _channelMembers[kv.Key] = kv.Value;
            _voiceMembers[kv.Key] = new DiscordVoiceMember
            {
                UserId = kv.Key,
                DisplayName = kv.Value,
                Username = kv.Value
            };
        }

        lock (_ledgerLock)
        {
            _intervals.Clear();
            foreach (var iv in intervals)
            {
                _intervals.Add(new SpeakingInterval
                {
                    UserId = iv.UserId,
                    StartUtc = iv.StartUtc,
                    EndUtc = iv.EndUtc
                });
            }
        }

        _isConnectedAndAuthed = true;
    }

    /// <summary>
    /// Queries Discord's exact mixer speaking ledger for [startedLocal .. endedLocal]:
    /// IsPureSolo == true iff EXACTLY ONE UserId was active inside [start + 120ms .. end - 60ms]
    /// AND ZERO other UserId overlapped anywhere inside [start - 150ms .. end + 100ms].
    /// </summary>
    public DiscordIpcAttribution QuerySoloSpeaker(DateTime startedLocal, DateTime endedLocal)
    {
        if (!_isConnectedAndAuthed)
            return default;

        DateTime nowUtc = DateTime.UtcNow;
        DateTime startUtc = startedLocal.ToUniversalTime();
        DateTime endUtc = endedLocal.ToUniversalTime();
        if (endUtc > nowUtc)
            endUtc = nowUtc;

        double durMs = (endUtc - startUtc).TotalMilliseconds;
        if (durMs < 200)
            return default;

        double trimLead = Math.Min(120.0, durMs * 0.18);
        double trimTail = Math.Min(60.0, durMs * 0.10);

        DateTime coreStart = startUtc.AddMilliseconds(trimLead);
        DateTime coreEnd = endUtc.AddMilliseconds(-trimTail);
        if (coreEnd <= coreStart)
        {
            coreStart = startUtc;
            coreEnd = endUtc;
        }

        DateTime guardStart = startUtc.AddMilliseconds(-150);
        DateTime guardEnd = endUtc.AddMilliseconds(100);

        var overlapMsByUser = new Dictionary<string, double>(StringComparer.Ordinal);
        var guardUsers = new HashSet<string>(StringComparer.Ordinal);

        lock (_ledgerLock)
        {
            PruneIntervalsNoLock(nowUtc);

            foreach (var iv in _intervals)
            {
                DateTime ivEnd = iv.EndUtc ?? nowUtc;
                // Auto-cap stale stuck intervals (>25s) just in case Discord dropped a SPEAKING_STOP
                if (iv.EndUtc == null && (nowUtc - iv.StartUtc).TotalSeconds > 25)
                    ivEnd = iv.StartUtc.AddSeconds(25);

                if (ivEnd > guardStart && iv.StartUtc < guardEnd)
                {
                    guardUsers.Add(iv.UserId);
                }

                DateTime ovStart = iv.StartUtc > coreStart ? iv.StartUtc : coreStart;
                DateTime ovEnd = ivEnd < coreEnd ? ivEnd : coreEnd;
                if (ovEnd > ovStart)
                {
                    overlapMsByUser[iv.UserId] = overlapMsByUser.GetValueOrDefault(iv.UserId, 0.0) + (ovEnd - ovStart).TotalMilliseconds;
                }
            }
        }

        if (overlapMsByUser.Count == 0)
            return default;

        var ranked = overlapMsByUser
            .Where(kv => kv.Value >= 80.0)
            .OrderByDescending(kv => kv.Value)
            .ToList();

        if (ranked.Count == 0)
            return default;

        if (ranked.Count == 1)
        {
            string soloUid = ranked[0].Key;
            double activeMs = ranked[0].Value;
            string name = ResolveDisplayName(soloUid);

            bool zeroGuardOverlap = guardUsers.Count == 1 && guardUsers.Contains(soloUid);
            bool pureSolo = zeroGuardOverlap && activeMs >= 180.0;
            return new DiscordIpcAttribution(soloUid, name, null, pureSolo);
        }

        double totalActive = ranked.Sum(x => x.Value);
        if (ranked[0].Value / totalActive >= 0.85)
        {
            string domUid = ranked[0].Key;
            return new DiscordIpcAttribution(domUid, ResolveDisplayName(domUid), null, IsPureSolo: false);
        }

        string summary = string.Join(" + ", ranked.Take(2).Select(x => ResolveDisplayName(x.Key)));
        return new DiscordIpcAttribution(null, null, summary, IsPureSolo: false);
    }

    private string ResolveDisplayName(string userId)
    {
        if (_channelMembers.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        return $"Pilot-{userId[^Math.Min(4, userId.Length)..]}";
    }

    private async Task<bool> OpenPipeAndHandshakeAsync(string clientId, CancellationToken token, bool quietErrors = false)
    {
        for (int i = 0; i <= 9; i++)
        {
            var candidate = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await candidate.ConnectAsync(750, token).ConfigureAwait(false);
                _pipe = candidate;
                break;
            }
            catch
            {
                candidate.Dispose();
            }
        }

        if (_pipe == null || !_pipe.IsConnected)
        {
            if (!quietErrors)
                SetStatus("Discord desktop client pipe not found (make sure Discord is running).", false);
            return false;
        }

        _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _readCts = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_readCts.Token));

        string handshake = JsonSerializer.Serialize(new { v = 1, client_id = clientId });
        await SendFrameAsync(OpHandshake, handshake, token).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        using var reg = timeoutCts.Token.Register(() => _readyTcs.TrySetResult(false));

        bool ready = await _readyTcs.Task.ConfigureAwait(false);
        if (!ready && !quietErrors)
            SetStatus("Discord IPC handshake rejected — verify your Discord Client ID is valid.", false);
        return ready;
    }

    private async Task<bool> TryAuthenticateAndSubscribeAsync(string accessToken, CancellationToken token)
    {
        var resp = await SendRpcCommandAsync(
            "AUTHENTICATE",
            new Dictionary<string, object?> { ["access_token"] = accessToken },
            TimeSpan.FromSeconds(8),
            token).ConfigureAwait(false);

        if (TryGetRpcErrorMessage(resp, out string? err))
        {
            SetStatus($"Discord IPC auth failed: {err}", false);
            return false;
        }

        if (resp.TryGetProperty("data", out var data))
        {
            if (data.TryGetProperty("user", out var user))
            {
                _authenticatedUserId = GetStringProp(user, "id");
                _authenticatedUsername = ExtractUserBestName(user, null);
                _authenticatedAvatarHash = GetStringProp(user, "avatar");
            }

            if (data.TryGetProperty("scopes", out var scopesEl) && scopesEl.ValueKind == JsonValueKind.Array)
            {
                var parsedScopes = new List<string>();
                foreach (var sc in scopesEl.EnumerateArray())
                {
                    if (sc.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sc.GetString()))
                        parsedScopes.Add(sc.GetString()!);
                }
                lock (_scopesLock)
                    _grantedScopes = parsedScopes;
            }
        }

        _isConnectedAndAuthed = true;

        // Preload guilds cache so voice & text channel guild names resolve immediately
        try { await GetGuildsAsync(token).ConfigureAwait(false); } catch { }

        // Subscribe to voice channel changes & voice settings updates
        await SendSubscribeAsync("VOICE_CHANNEL_SELECT", null, subscribe: true, token).ConfigureAwait(false);
        try
        {
            await SendSubscribeAsync("VOICE_SETTINGS_UPDATE", null, subscribe: true, token).ConfigureAwait(false);
            await SyncVoiceSettingsAsync(token).ConfigureAwait(false);
        }
        catch { }

        await SyncSelectedVoiceChannelAsync(token).ConfigureAwait(false);

        // Restore desired/persisted text channel subscription
        string restoreChannelId = _desiredTextChannelId;
        string restoreGuildId = _desiredTextGuildId;
        if (string.IsNullOrWhiteSpace(restoreChannelId) && InitialTextChannelProvider != null)
        {
            var (gId, cId) = InitialTextChannelProvider();
            restoreGuildId = gId;
            restoreChannelId = cId;
        }

        if (!string.IsNullOrWhiteSpace(restoreChannelId))
        {
            _ = Task.Run(async () =>
            {
                try { await SelectTextChannelAsync(restoreChannelId, restoreGuildId, _readCts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
                catch { }
            });
        }
        else
        {
            TextChannelChanged?.Invoke();
        }

        return true;
    }

    private async Task SyncVoiceSettingsAsync(CancellationToken token)
    {
        var resp = await SendRpcCommandAsync(
            "GET_VOICE_SETTINGS",
            new Dictionary<string, object?>(),
            TimeSpan.FromSeconds(5),
            token).ConfigureAwait(false);

        if (!TryGetRpcErrorMessage(resp, out _) &&
            resp.TryGetProperty("data", out var data) &&
            data.ValueKind == JsonValueKind.Object)
        {
            ApplyVoiceSettingsElement(data);
            VoiceStateChanged?.Invoke();
        }
    }

    private void ApplyVoiceSettingsElement(JsonElement data)
    {
        lock (_voiceSettingsLock)
        {
            if (data.TryGetProperty("mute", out var mEl) && (mEl.ValueKind == JsonValueKind.True || mEl.ValueKind == JsonValueKind.False))
                _voiceSettings.Mute = mEl.GetBoolean();
            if (data.TryGetProperty("deaf", out var dEl) && (dEl.ValueKind == JsonValueKind.True || dEl.ValueKind == JsonValueKind.False))
                _voiceSettings.Deaf = dEl.GetBoolean();
            if (data.TryGetProperty("noise_suppression", out var nsEl) && (nsEl.ValueKind == JsonValueKind.True || nsEl.ValueKind == JsonValueKind.False))
                _voiceSettings.NoiseSuppression = nsEl.GetBoolean();
            if (data.TryGetProperty("echo_cancellation", out var ecEl) && (ecEl.ValueKind == JsonValueKind.True || ecEl.ValueKind == JsonValueKind.False))
                _voiceSettings.EchoCancellation = ecEl.GetBoolean();
            if (data.TryGetProperty("input", out var inEl) && inEl.ValueKind == JsonValueKind.Object &&
                inEl.TryGetProperty("volume", out var iv) && iv.TryGetDouble(out double inVol))
                _voiceSettings.InputVolume = Math.Round(inVol, 1);
            if (data.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.Object &&
                outEl.TryGetProperty("volume", out var ov) && ov.TryGetDouble(out double outVol))
                _voiceSettings.OutputVolume = Math.Round(outVol, 1);
            if (data.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.Object)
            {
                string mt = GetStringProp(modeEl, "type");
                if (!string.IsNullOrWhiteSpace(mt))
                    _voiceSettings.ModeType = mt;
            }
        }
    }

    private async Task SyncSelectedVoiceChannelAsync(CancellationToken token)
    {
        var resp = await SendRpcCommandAsync(
            "GET_SELECTED_VOICE_CHANNEL",
            new Dictionary<string, object?>(),
            TimeSpan.FromSeconds(6),
            token).ConfigureAwait(false);

        if (TryGetRpcErrorMessage(resp, out string? err))
        {
            SetStatus($"Connected as {_authenticatedUsername} · Note: missing 'rpc.voice.read' scope ({err})", true);
            VoiceStateChanged?.Invoke();
            return;
        }

        if (!resp.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
        {
            await SwitchSubscribedVoiceChannelAsync(null, string.Empty, string.Empty, null, token).ConfigureAwait(false);
            return;
        }

        string? chanId = data.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        string chanName = data.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "Voice") : "Voice";
        string guildId = GetStringProp(data, "guild_id");
        JsonElement? voiceStates = data.TryGetProperty("voice_states", out var vsEl) && vsEl.ValueKind == JsonValueKind.Array
            ? vsEl
            : null;

        await SwitchSubscribedVoiceChannelAsync(chanId, chanName, guildId, voiceStates, token).ConfigureAwait(false);
    }

    private async Task SwitchSubscribedVoiceChannelAsync(
        string? newChannelId,
        string channelName,
        string guildId,
        JsonElement? initialVoiceStates,
        CancellationToken token)
    {
        string? oldId = _subscribedChannelId;
        if (!string.IsNullOrEmpty(oldId) && !string.Equals(oldId, newChannelId, StringComparison.Ordinal))
        {
            foreach (var evt in ChannelScopedEvents)
            {
                try { await SendSubscribeAsync(evt, oldId, subscribe: false, token).ConfigureAwait(false); } catch { }
            }
        }

        _subscribedChannelId = newChannelId;
        _subscribedChannelName = channelName;
        _subscribedGuildId = guildId;
        _channelMembers.Clear();
        _voiceMembers.Clear();

        lock (_ledgerLock)
        {
            _intervals.Clear();
        }

        if (string.IsNullOrEmpty(newChannelId))
        {
            SetStatus($"⚡ IPC Connected ({_authenticatedUsername}) · Join any Discord voice channel to harvest", true);
            VoiceStateChanged?.Invoke();
            return;
        }

        if (initialVoiceStates.HasValue)
        {
            foreach (var vs in initialVoiceStates.Value.EnumerateArray())
            {
                UpsertVoiceStateMember(vs);
            }
        }

        foreach (var evt in ChannelScopedEvents)
        {
            await SendSubscribeAsync(evt, newChannelId, subscribe: true, token).ConfigureAwait(false);
        }

        UpdateChannelStatusBanner();
        VoiceStateChanged?.Invoke();
    }

    private void UpsertVoiceStateMember(JsonElement vs)
    {
        if (!vs.TryGetProperty("user", out var userEl) ||
            !userEl.TryGetProperty("id", out var idEl))
            return;

        string? uid = idEl.GetString();
        if (string.IsNullOrEmpty(uid))
            return;

        string? nick = vs.TryGetProperty("nick", out var nickEl) && nickEl.ValueKind == JsonValueKind.String
            ? nickEl.GetString()
            : null;

        string clean = ExtractUserBestName(userEl, nick);
        if (!string.IsNullOrEmpty(clean))
            _channelMembers[uid] = clean;

        bool serverMute = false;
        bool serverDeaf = false;
        bool selfMute = false;
        bool selfDeaf = false;
        bool suppress = false;

        if (vs.TryGetProperty("voice_state", out var vst) && vst.ValueKind == JsonValueKind.Object)
        {
            serverMute = GetBoolProp(vst, "mute");
            serverDeaf = GetBoolProp(vst, "deaf");
            selfMute = GetBoolProp(vst, "self_mute");
            selfDeaf = GetBoolProp(vst, "self_deaf");
            suppress = GetBoolProp(vst, "suppress");
        }

        bool localMute = GetBoolProp(vs, "mute");
        double volume = vs.TryGetProperty("volume", out var volEl) && volEl.TryGetDouble(out double v)
            ? Math.Round(v, 1)
            : 100.0;

        string username = GetStringProp(userEl, "username");
        string avatarHash = GetStringProp(userEl, "avatar");
        bool isSelf = string.Equals(uid, _authenticatedUserId, StringComparison.Ordinal);

        _voiceMembers.AddOrUpdate(
            uid,
            _ => new DiscordVoiceMember
            {
                UserId = uid,
                DisplayName = string.IsNullOrEmpty(clean) ? username : clean,
                Username = username,
                AvatarHash = avatarHash,
                IsSelf = isSelf,
                IsMuted = serverMute || localMute,
                IsDeafened = serverDeaf,
                IsSelfMuted = selfMute,
                IsSelfDeafened = selfDeaf,
                IsSuppressed = suppress,
                Volume = volume
            },
            (_, existing) =>
            {
                existing.DisplayName = string.IsNullOrEmpty(clean) ? existing.DisplayName : clean;
                if (!string.IsNullOrEmpty(username)) existing.Username = username;
                if (!string.IsNullOrEmpty(avatarHash)) existing.AvatarHash = avatarHash;
                existing.IsSelf = isSelf;
                existing.IsMuted = serverMute || localMute;
                existing.IsDeafened = serverDeaf;
                existing.IsSelfMuted = selfMute;
                existing.IsSelfDeafened = selfDeaf;
                existing.IsSuppressed = suppress;
                existing.Volume = volume;
                return existing;
            });
    }

    private static string ExtractUserBestName(JsonElement userEl, string? guildNick)
    {
        string? raw = !string.IsNullOrWhiteSpace(guildNick) ? guildNick : null;

        if (string.IsNullOrWhiteSpace(raw) &&
            userEl.TryGetProperty("global_name", out var gn) &&
            gn.ValueKind == JsonValueKind.String)
        {
            raw = gn.GetString();
        }

        if (string.IsNullOrWhiteSpace(raw) &&
            userEl.TryGetProperty("username", out var un) &&
            un.ValueKind == JsonValueKind.String)
        {
            raw = un.GetString();
        }

        return SquadRosterService.ExtractCleanUsername(raw) ?? (raw?.Trim() ?? "Pilot");
    }

    private static DiscordTextMessage? ParseTextMessage(JsonElement msgEl, string fallbackChannelId)
    {
        if (msgEl.ValueKind != JsonValueKind.Object)
            return null;

        string id = GetStringProp(msgEl, "id");
        if (string.IsNullOrEmpty(id))
            return null;

        string authorId = string.Empty;
        string authorName = "Unknown";
        string avatarHash = string.Empty;
        bool isBot = false;

        string? nick = msgEl.TryGetProperty("nick", out var nickEl) && nickEl.ValueKind == JsonValueKind.String
            ? nickEl.GetString()
            : null;

        if (msgEl.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object)
        {
            authorId = GetStringProp(authorEl, "id");
            avatarHash = GetStringProp(authorEl, "avatar");
            isBot = GetBoolProp(authorEl, "bot");
            authorName = ExtractUserBestName(authorEl, nick);
        }

        string authorColor = GetStringProp(msgEl, "author_color");
        string content = GetStringProp(msgEl, "content");

        // Resolve <@userId> mentions using Discord's mentions array when present
        if (!string.IsNullOrEmpty(content) &&
            msgEl.TryGetProperty("mentions", out var mentionsEl) &&
            mentionsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var mUser in mentionsEl.EnumerateArray())
            {
                string mId = GetStringProp(mUser, "id");
                if (string.IsNullOrEmpty(mId))
                    continue;
                string mName = ExtractUserBestName(mUser, null);
                content = content
                    .Replace($"<@{mId}>", $"@{mName}", StringComparison.Ordinal)
                    .Replace($"<@!{mId}>", $"@{mName}", StringComparison.Ordinal);
            }
        }

        if (!string.IsNullOrEmpty(content))
            content = CustomEmojiRegex.Replace(content, ":$1:");

        DateTime tsUtc = DateTime.UtcNow;
        string tsStr = GetStringProp(msgEl, "timestamp");
        if (!string.IsNullOrEmpty(tsStr) && DateTimeOffset.TryParse(tsStr, out var dto))
            tsUtc = dto.UtcDateTime;

        DateTime? editedUtc = null;
        string edStr = GetStringProp(msgEl, "edited_timestamp");
        if (!string.IsNullOrEmpty(edStr) && DateTimeOffset.TryParse(edStr, out var edDto))
            editedUtc = edDto.UtcDateTime;

        string attachmentSummary = string.Empty;
        if (msgEl.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var att in attEl.EnumerateArray())
            {
                string fn = GetStringProp(att, "filename");
                names.Add(string.IsNullOrWhiteSpace(fn) ? "attachment" : fn);
            }
            if (names.Count == 1)
                attachmentSummary = $"[Attachment: {names[0]}]";
            else if (names.Count > 1)
                attachmentSummary = $"[{names.Count} attachments: {string.Join(", ", names.Take(2))}]";
        }

        string embedSummary = string.Empty;
        if (msgEl.TryGetProperty("embeds", out var embEl) && embEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var emb in embEl.EnumerateArray())
            {
                string title = GetStringProp(emb, "title");
                string desc = GetStringProp(emb, "description");
                string snippet = !string.IsNullOrWhiteSpace(title) ? title : desc;
                if (!string.IsNullOrWhiteSpace(snippet))
                {
                    embedSummary = Truncate(snippet.Replace("\r", " ").Replace("\n", " "), 120);
                    break;
                }
            }
        }

        string replyAuthor = string.Empty;
        string replySnippet = string.Empty;
        if (msgEl.TryGetProperty("referenced_message", out var refEl) && refEl.ValueKind == JsonValueKind.Object)
        {
            if (refEl.TryGetProperty("author", out var refAuthor) && refAuthor.ValueKind == JsonValueKind.Object)
                replyAuthor = ExtractUserBestName(refAuthor, null);
            replySnippet = Truncate(GetStringProp(refEl, "content").Replace("\r", " ").Replace("\n", " "), 64);
        }

        return new DiscordTextMessage
        {
            Id = id,
            ChannelId = string.IsNullOrEmpty(GetStringProp(msgEl, "channel_id")) ? fallbackChannelId : GetStringProp(msgEl, "channel_id"),
            AuthorId = authorId,
            AuthorName = authorName,
            AuthorColorHex = authorColor,
            AvatarHash = avatarHash,
            Content = content,
            TimestampUtc = tsUtc,
            EditedTimestampUtc = editedUtc,
            AttachmentSummary = attachmentSummary,
            EmbedSummary = embedSummary,
            ReplyToAuthor = replyAuthor,
            ReplyToSnippet = replySnippet,
            IsBot = isBot,
            IsPinned = GetBoolProp(msgEl, "pinned")
        };
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        byte[] header = new byte[8];
        try
        {
            while (!token.IsCancellationRequested && _pipe is { IsConnected: true })
            {
                if (!await ReadExactAsync(_pipe, header, 8, token).ConfigureAwait(false))
                    break;

                int op = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                if (len < 0 || len > 4 * 1024 * 1024)
                    break;

                byte[] payload = new byte[len];
                if (len > 0 && !await ReadExactAsync(_pipe, payload, len, token).ConfigureAwait(false))
                    break;

                if (op == OpPing)
                {
                    await SendRawFrameAsync(OpPong, payload, token).ConfigureAwait(false);
                    continue;
                }

                if (op == OpClose)
                    break;

                if (op != OpFrame || len == 0)
                    continue;

                using var doc = JsonDocument.Parse(payload);
                JsonElement root = doc.RootElement.Clone();

                string? nonce = root.TryGetProperty("nonce", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()
                    : null;

                if (!string.IsNullOrEmpty(nonce) && _pendingRpc.TryRemove(nonce, out var tcs))
                {
                    tcs.TrySetResult(root);
                    continue;
                }

                string? cmd = root.TryGetProperty("cmd", out var cmdEl) ? cmdEl.GetString() : null;
                string? evt = root.TryGetProperty("evt", out var evtEl) && evtEl.ValueKind == JsonValueKind.String
                    ? evtEl.GetString()
                    : null;

                if (string.Equals(cmd, "DISPATCH", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(evt))
                {
                    HandleDispatchEvent(evt, root);
                }
            }
        }
        catch { }
        finally
        {
            bool wasAuthed = _isConnectedAndAuthed;
            _isConnectedAndAuthed = false;
            _readyTcs?.TrySetResult(false);
            foreach (var kv in _pendingRpc)
                kv.Value.TrySetCanceled();
            _pendingRpc.Clear();

            if (wasAuthed && !_disposed)
            {
                SetStatus("Discord IPC connection closed — auto-reconnecting when Discord is active…", false);
                VoiceStateChanged?.Invoke();
                TextChannelChanged?.Invoke();
            }
        }
    }

    private void HandleDispatchEvent(string evt, JsonElement root)
    {
        if (string.Equals(evt, "READY", StringComparison.OrdinalIgnoreCase))
        {
            _readyTcs?.TrySetResult(true);
            return;
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return;

        switch (evt)
        {
            case "VOICE_CHANNEL_SELECT":
            {
                _ = Task.Run(async () =>
                {
                    try { await SyncSelectedVoiceChannelAsync(_readCts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                });
                break;
            }

            case "VOICE_SETTINGS_UPDATE":
            {
                ApplyVoiceSettingsElement(data);
                VoiceStateChanged?.Invoke();
                break;
            }

            case "VOICE_STATE_CREATE":
            case "VOICE_STATE_UPDATE":
            {
                UpsertVoiceStateMember(data);
                UpdateChannelStatusBanner();
                VoiceStateChanged?.Invoke();
                break;
            }

            case "VOICE_STATE_DELETE":
            {
                if (data.TryGetProperty("user", out var u) && u.TryGetProperty("id", out var idEl))
                {
                    string? uid = idEl.GetString();
                    if (!string.IsNullOrEmpty(uid))
                    {
                        _channelMembers.TryRemove(uid, out _);
                        _voiceMembers.TryRemove(uid, out _);
                        CloseOpenInterval(uid, DateTime.UtcNow);
                        UpdateChannelStatusBanner();
                        VoiceStateChanged?.Invoke();
                    }
                }
                break;
            }

            case "SPEAKING_START":
            {
                string? uid = data.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
                if (!string.IsNullOrEmpty(uid))
                {
                    var nowUtc = DateTime.UtcNow;
                    if (_voiceMembers.TryGetValue(uid, out var vm))
                    {
                        vm.IsSpeaking = true;
                        vm.LastSpokeUtc = nowUtc;
                    }
                    VoiceStateChanged?.Invoke();

                    // Ignore local user (self) for Whisper ledger — self audio never plays through Discord output,
                    // and ignoring self prevents status spam & false overlap in Whisper speaker attribution!
                    if (!string.Equals(uid, _authenticatedUserId, StringComparison.Ordinal))
                    {
                        lock (_ledgerLock)
                        {
                            PruneIntervalsNoLock(nowUtc);
                            bool alreadyOpen = _intervals.Any(iv => iv.EndUtc == null && iv.UserId == uid);
                            if (!alreadyOpen)
                            {
                                _intervals.Add(new SpeakingInterval
                                {
                                    UserId = uid,
                                    StartUtc = nowUtc
                                });
                            }
                        }

                        string name = ResolveDisplayName(uid);
                        LiveSpeakerStarted?.Invoke(uid, name);
                    }
                }
                break;
            }

            case "SPEAKING_STOP":
            {
                string? uid = data.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
                if (!string.IsNullOrEmpty(uid))
                {
                    if (_voiceMembers.TryGetValue(uid, out var vm))
                    {
                        vm.IsSpeaking = false;
                    }
                    VoiceStateChanged?.Invoke();

                    if (!string.Equals(uid, _authenticatedUserId, StringComparison.Ordinal))
                    {
                        CloseOpenInterval(uid, DateTime.UtcNow);
                    }
                }
                break;
            }

            case "MESSAGE_CREATE":
            case "MESSAGE_UPDATE":
            {
                string chanId = GetStringProp(data, "channel_id");
                JsonElement msgObj = data.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : data;

                if (string.IsNullOrEmpty(chanId))
                    chanId = GetStringProp(msgObj, "channel_id");

                string? activeChan;
                lock (_textLock)
                    activeChan = _monitoredTextChannelId;

                if (string.IsNullOrEmpty(activeChan) || !string.Equals(chanId, activeChan, StringComparison.Ordinal))
                    break;

                var parsed = ParseTextMessage(msgObj, activeChan);
                if (parsed == null)
                    break;

                lock (_textLock)
                {
                    int idx = _textMessages.FindIndex(m => string.Equals(m.Id, parsed.Id, StringComparison.Ordinal));
                    if (idx >= 0)
                        _textMessages[idx] = parsed;
                    else
                    {
                        _textMessages.Add(parsed);
                        if (_textMessages.Count > MaxStoredTextMessages)
                            _textMessages.RemoveRange(0, _textMessages.Count - MaxStoredTextMessages);
                    }
                }

                TextMessageUpserted?.Invoke(parsed.Clone());
                break;
            }

            case "MESSAGE_DELETE":
            {
                string chanId = GetStringProp(data, "channel_id");
                string msgId = GetStringProp(data, "id");
                if (string.IsNullOrEmpty(msgId) && data.TryGetProperty("message", out var nested))
                    msgId = GetStringProp(nested, "id");

                string? activeChan;
                lock (_textLock)
                    activeChan = _monitoredTextChannelId;

                if (string.IsNullOrEmpty(activeChan) || string.IsNullOrEmpty(msgId))
                    break;
                if (!string.IsNullOrEmpty(chanId) && !string.Equals(chanId, activeChan, StringComparison.Ordinal))
                    break;

                bool removed;
                lock (_textLock)
                    removed = _textMessages.RemoveAll(m => string.Equals(m.Id, msgId, StringComparison.Ordinal)) > 0;

                if (removed)
                    TextMessageDeleted?.Invoke(activeChan, msgId);
                break;
            }
        }
    }

    private void CloseOpenInterval(string uid, DateTime endUtc)
    {
        lock (_ledgerLock)
        {
            for (int i = _intervals.Count - 1; i >= 0; i--)
            {
                if (_intervals[i].EndUtc == null && _intervals[i].UserId == uid)
                {
                    _intervals[i].EndUtc = endUtc;
                }
            }
        }
    }

    private void PruneIntervalsNoLock(DateTime nowUtc)
    {
        DateTime cutoff = nowUtc.AddSeconds(-30);
        _intervals.RemoveAll(iv => iv.EndUtc.HasValue && iv.EndUtc.Value < cutoff);
    }

    private void UpdateChannelStatusBanner()
    {
        if (!_isConnectedAndAuthed || string.IsNullOrEmpty(_subscribedChannelId))
            return;

        SetStatus(
            $"⚡ IPC Connected ({_authenticatedUsername}) · Watching #{_subscribedChannelName} ({_channelMembers.Count} pilot{(_channelMembers.Count == 1 ? "" : "s")}) · 0% poll CPU",
            true);
    }

    private async Task SendSubscribeAsync(string evtName, string? channelId, bool subscribe, CancellationToken token)
    {
        var args = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(channelId))
            args["channel_id"] = channelId;

        string nonce = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[nonce] = tcs;

        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = subscribe ? "SUBSCRIBE" : "UNSUBSCRIBE",
            ["args"] = args,
            ["evt"] = evtName,
            ["nonce"] = nonce
        };

        await SendFrameAsync(OpFrame, JsonSerializer.Serialize(payload), token).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        using var reg = cts.Token.Register(() => tcs.TrySetCanceled());
        try { await tcs.Task.ConfigureAwait(false); } catch { _pendingRpc.TryRemove(nonce, out _); }
    }

    private async Task<JsonElement> SendRpcCommandAsync(
        string cmd,
        Dictionary<string, object?> args,
        TimeSpan timeout,
        CancellationToken token)
    {
        string nonce = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[nonce] = tcs;

        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = cmd,
            ["args"] = args,
            ["nonce"] = nonce
        };

        await SendFrameAsync(OpFrame, JsonSerializer.Serialize(payload), token).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        using var reg = cts.Token.Register(() =>
        {
            if (_pendingRpc.TryRemove(nonce, out var pending))
                pending.TrySetException(new TimeoutException($"Discord IPC command '{cmd}' timed out."));
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task SendFrameAsync(int opcode, string json, CancellationToken token)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        await SendRawFrameAsync(opcode, utf8, token).ConfigureAwait(false);
    }

    private async Task SendRawFrameAsync(int opcode, byte[] payload, CancellationToken token)
    {
        if (_pipe == null || !_pipe.IsConnected)
            throw new IOException("Discord IPC pipe is not connected.");

        byte[] frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 8, payload.Length);

        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _pipe.WriteAsync(frame, token).ConfigureAwait(false);
            await _pipe.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken token)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), token).ConfigureAwait(false);
            if (read <= 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static (string Verifier, string Challenge) GeneratePkcePair()
    {
        byte[] randomBytes = RandomNumberGenerator.GetBytes(48);
        string verifier = Base64UrlEncode(randomBytes);
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        string challenge = Base64UrlEncode(hash);
        return (verifier, challenge);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<StoredDiscordToken?> ExchangeCodeForTokenAsync(
        string clientId,
        string code,
        string codeVerifier,
        string redirectUri,
        string clientSecret,
        IEnumerable<string> scopes,
        CancellationToken token)
    {
        var attempts = new List<Dictionary<string, string>>
        {
            BuildTokenForm(clientId, code, codeVerifier, includeRedirect: false, redirectUri, clientSecret),
            BuildTokenForm(clientId, code, codeVerifier, includeRedirect: true, redirectUri, clientSecret)
        };

        string lastError = string.Empty;
        foreach (var form in attempts)
        {
            using var content = new FormUrlEncodedContent(form);
            using var resp = await Http.PostAsync("https://discord.com/api/oauth2/token", content, token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return ParseTokenResponse(clientId, body, scopes);
            }

            lastError = body;
        }

        SetStatus($"Token exchange failed — enable 'Public Client' in Discord Dev Portal OAuth2 (or supply Client Secret): {Truncate(lastError, 90)}", false);
        return null;
    }

    private static Dictionary<string, string> BuildTokenForm(
        string clientId,
        string code,
        string codeVerifier,
        bool includeRedirect,
        string redirectUri,
        string clientSecret)
    {
        var dict = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = codeVerifier
        };

        if (includeRedirect && !string.IsNullOrWhiteSpace(redirectUri))
            dict["redirect_uri"] = redirectUri.Trim();
        if (!string.IsNullOrWhiteSpace(clientSecret))
            dict["client_secret"] = clientSecret.Trim();
        return dict;
    }

    private async Task<StoredDiscordToken?> TryRefreshTokenAsync(
        string clientId,
        string clientSecret,
        string refreshToken,
        IEnumerable<string> fallbackScopes,
        CancellationToken token)
    {
        try
        {
            var dict = new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            };
            if (!string.IsNullOrWhiteSpace(clientSecret))
                dict["client_secret"] = clientSecret.Trim();

            using var content = new FormUrlEncodedContent(dict);
            using var resp = await Http.PostAsync("https://discord.com/api/oauth2/token", content, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return ParseTokenResponse(clientId, body, fallbackScopes);
        }
        catch
        {
            return null;
        }
    }

    private static StoredDiscordToken? ParseTokenResponse(string clientId, string json, IEnumerable<string> fallbackScopes)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
        if (string.IsNullOrWhiteSpace(access))
            return null;

        string refresh = root.TryGetProperty("refresh_token", out var r) ? (r.GetString() ?? string.Empty) : string.Empty;
        int expiresIn = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out int sec) ? sec : 604800;

        var parsedScopes = new List<string>();
        if (root.TryGetProperty("scope", out var scEl) && scEl.ValueKind == JsonValueKind.String)
        {
            parsedScopes.AddRange((scEl.GetString() ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        if (parsedScopes.Count == 0 && fallbackScopes != null)
            parsedScopes.AddRange(fallbackScopes);

        return new StoredDiscordToken
        {
            ClientId = clientId,
            AccessToken = access,
            RefreshToken = refresh,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn),
            Scopes = parsedScopes
        };
    }

    private static string GetStringProp(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var el) &&
            el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static bool GetBoolProp(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var el) &&
            (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
        {
            return el.GetBoolean();
        }
        return false;
    }

    private static bool TryGetRpcErrorMessage(JsonElement resp, out string? message)
    {
        message = null;
        if (resp.TryGetProperty("evt", out var evt) &&
            evt.ValueKind == JsonValueKind.String &&
            string.Equals(evt.GetString(), "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            if (resp.TryGetProperty("data", out var data) &&
                data.TryGetProperty("message", out var msgEl))
            {
                message = msgEl.GetString();
            }
            message ??= "RPC Error";
            return true;
        }
        return false;
    }

    private static StoredDiscordToken? LoadSavedToken()
    {
        try
        {
            if (File.Exists(TokenFilePath))
                return JsonSerializer.Deserialize<StoredDiscordToken>(File.ReadAllText(TokenFilePath), JsonOpts);
        }
        catch { }
        return null;
    }

    private static void SaveToken(StoredDiscordToken record)
    {
        try
        {
            File.WriteAllText(TokenFilePath, JsonSerializer.Serialize(record, JsonOpts));
        }
        catch { }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    private void ClosePipeInternal()
    {
        _isConnectedAndAuthed = false;
        _subscribedChannelId = null;
        _subscribedChannelName = string.Empty;
        _subscribedGuildId = string.Empty;
        _channelMembers.Clear();
        _voiceMembers.Clear();
        lock (_textLock)
        {
            _monitoredTextChannelId = null;
            _textMessages.Clear();
        }
        try { _readCts?.Cancel(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _readCts?.Dispose();
        _readCts = null;
    }

    private void SetStatus(string text, bool connected)
    {
        StatusText = text;
        StatusChanged?.Invoke(text, connected);
    }

    public void Dispose()
    {
        _disposed = true;
        try { _supervisorCts?.Cancel(); } catch { }
        ClosePipeInternal();
        _writeLock.Dispose();
        _connectLock.Dispose();
        _supervisorCts?.Dispose();
    }
}
