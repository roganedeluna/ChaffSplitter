using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ChaffSplitter.Models;

namespace ChaffSplitter.Services;

public sealed class XeneonTranscriptItem
{
    public string Id { get; init; } = string.Empty;
    public string UtteranceId { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; }
    public string TimeText { get; init; } = string.Empty;
    public string Channel { get; init; } = "discord";
    public string SourceLabel { get; init; } = "DISC";
    public string SpeakerId { get; init; } = string.Empty;
    public string SpeakerLabel { get; init; } = string.Empty;
    public string SpeakerColor { get; init; } = "#B197FC";
    public string Text { get; init; } = string.Empty;
    public bool IsInterim { get; init; }
    public bool IsPriority { get; init; }
    public string MatchedKeyword { get; init; } = string.Empty;
    public long InferenceLatencyMs { get; init; }
}

/// <summary>
/// Strictly localhost HTTP + Server-Sent Events (SSE) companion bridge for the Corsair Xeneon Edge
/// Discord Comms HUD widget (http://127.0.0.1:7845). Zero external packages; zero cloud exposure.
/// </summary>
public sealed class XeneonBridgeService : IDisposable
{
    private const int MaxTranscriptHistory = 120;
    private const int MaxAvatarCacheEntries = 256;

    private static readonly Regex SnowflakeRegex = new(@"^\d{15,22}$", RegexOptions.Compiled);
    private static readonly Regex AvatarHashRegex = new(@"^[a-zA-Z0-9_]{8,80}$", RegexOptions.Compiled);

    private static readonly HttpClient AvatarHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class SseClient : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public HttpListenerResponse Response { get; }
        public Stream Output { get; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public volatile bool Closed;

        public SseClient(HttpListenerResponse response)
        {
            Response = response;
            Output = response.OutputStream;
        }

        public void Dispose()
        {
            Closed = true;
            try { Output.Dispose(); } catch { }
            try { Response.Close(); } catch { }
            WriteLock.Dispose();
        }
    }

    private readonly DiscordIpcSpeakerService _discordIpc;
    private readonly SettingsService _settingsService;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private readonly object _transcriptLock = new();
    private readonly List<XeneonTranscriptItem> _transcripts = new();

    private readonly ConcurrentDictionary<Guid, SseClient> _sseClients = new();
    private readonly ConcurrentDictionary<string, byte[]> _avatarCache = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _keepAliveTask;

    private int _port = 7845;
    private volatile bool _isRunning;
    private volatile bool _disposed;

    // Live whisper & capture status mirror
    private volatile bool _whisperReady;
    private volatile bool _whisperGpu;
    private volatile string _whisperStatus = "Initializing local voice engine…";
    private volatile bool _discordCaptureRunning;
    private volatile string _discordCaptureStatus = "Discord transcription standby";
    private double _discordVuNorm;
    private double _discordVuDb = -60.0;
    private volatile bool _discordSpeechActive;
    private DateTime _lastVuBroadcastUtc = DateTime.MinValue;
    private int _simCounter;

    public bool IsRunning => _isRunning;
    public int Port => _port;
    public int ConnectedClientCount => _sseClients.Count;
    public string StatusText { get; private set; } = "Xeneon Bridge stopped";

    public Func<bool, Task>? SetDiscordTranscriptionHandler { get; set; }
    public Func<bool, Task<bool>>? TriggerDiscordConnectHandler { get; set; }
    public Action<string, string>? PersistSelectedTextChannelHandler { get; set; }
    public Action? ClearTranscriptsHandler { get; set; }

    public event Action<string, int>? StatusChanged;

    public XeneonBridgeService(DiscordIpcSpeakerService discordIpc, SettingsService settingsService)
    {
        _discordIpc = discordIpc;
        _settingsService = settingsService;

        _discordIpc.StatusChanged += (_, _) => BroadcastEvent("status", BuildStatusPayload());
        _discordIpc.VoiceStateChanged += () => BroadcastEvent("voice", BuildVoicePayload());
        _discordIpc.TextChannelChanged += () => BroadcastEvent("text_channel", _discordIpc.GetTextSnapshot());
        _discordIpc.TextMessageUpserted += msg => BroadcastEvent("text_message", msg);
        _discordIpc.TextMessageDeleted += (chId, msgId) => BroadcastEvent("text_delete", new { channelId = chId, messageId = msgId });
    }

    public void Start(int port = 7845)
    {
        if (_disposed || _isRunning)
            return;

        _port = Math.Clamp(port, 1024, 65535);
        _cts = new CancellationTokenSource();

        if (!TryStartListener(_port))
        {
            SetStatus($"Xeneon Bridge failed to bind 127.0.0.1:{_port}");
            return;
        }

        _isRunning = true;
        SetStatus($"Xeneon Bridge active on http://127.0.0.1:{_port}");
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(_cts.Token));
    }

    private bool TryStartListener(int port)
    {
        // Try binding both localhost and 127.0.0.1 (neither requires admin on Windows),
        // falling back to 127.0.0.1-only if localhost is reserved.
        string[][] prefixSets =
        {
            new[] { $"http://127.0.0.1:{port}/", $"http://localhost:{port}/" },
            new[] { $"http://127.0.0.1:{port}/" }
        };

        foreach (var set in prefixSets)
        {
            var candidate = new HttpListener();
            try
            {
                foreach (var p in set)
                    candidate.Prefixes.Add(p);
                candidate.Start();
                _listener = candidate;
                return true;
            }
            catch
            {
                try { candidate.Close(); } catch { }
            }
        }

        return false;
    }

    public void UpdateWhisperModelStatus(string status, bool isReady, bool isGpu)
    {
        _whisperStatus = status;
        _whisperReady = isReady;
        _whisperGpu = isGpu;
        BroadcastEvent("status", BuildStatusPayload());
    }

    public void UpdateDiscordCaptureStatus(bool isRunning, string statusText)
    {
        _discordCaptureRunning = isRunning;
        _discordCaptureStatus = statusText;
        BroadcastEvent("status", BuildStatusPayload());
    }

    public void UpdateDiscordAudioLevel(double norm, double db, bool speechActive)
    {
        bool prevSpeech = _discordSpeechActive;
        _discordVuNorm = norm;
        _discordVuDb = db;
        _discordSpeechActive = speechActive;

        if (_sseClients.IsEmpty)
            return;

        var now = DateTime.UtcNow;
        bool stateFlip = prevSpeech != speechActive;
        if (stateFlip || (speechActive && (now - _lastVuBroadcastUtc).TotalMilliseconds >= 125))
        {
            _lastVuBroadcastUtc = now;
            BroadcastEvent("vu", new { norm = Math.Round(norm, 3), db = Math.Round(db, 1), speech = speechActive });
        }
    }

    public void PublishCommMessage(CommMessage msg)
    {
        if (msg.Channel != CommChannelKind.Secondary && msg.Channel != CommChannelKind.System)
            return;

        var item = new XeneonTranscriptItem
        {
            Id = msg.Id.ToString("N"),
            UtteranceId = msg.UtteranceId.ToString("N"),
            Timestamp = msg.Timestamp,
            TimeText = msg.FormattedTime,
            Channel = msg.Channel == CommChannelKind.System ? "system" : "discord",
            SourceLabel = string.IsNullOrWhiteSpace(msg.SourceLabel) ? "DISC" : msg.SourceLabel,
            SpeakerId = msg.SpeakerId ?? string.Empty,
            SpeakerLabel = string.IsNullOrWhiteSpace(msg.SpeakerLabel) ? "Discord Voice" : msg.SpeakerLabel,
            SpeakerColor = string.IsNullOrWhiteSpace(msg.SpeakerColorHex) ? "#B197FC" : msg.SpeakerColorHex,
            Text = msg.Text ?? string.Empty,
            IsInterim = msg.IsInterim,
            IsPriority = msg.IsPriority,
            MatchedKeyword = msg.MatchedKeyword ?? string.Empty,
            InferenceLatencyMs = msg.InferenceLatencyMs
        };

        lock (_transcriptLock)
        {
            int idx = _transcripts.FindIndex(t => string.Equals(t.UtteranceId, item.UtteranceId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _transcripts[idx] = item;
            }
            else
            {
                _transcripts.Add(item);
                if (_transcripts.Count > MaxTranscriptHistory)
                    _transcripts.RemoveRange(0, _transcripts.Count - MaxTranscriptHistory);
            }
        }

        BroadcastEvent("transcript", item);
    }

    public void ClearTranscripts()
    {
        lock (_transcriptLock)
            _transcripts.Clear();
        BroadcastEvent("transcript_clear", new { clearedAtUtc = DateTime.UtcNow });
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is { IsListening: true })
        {
            try
            {
                var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleRequestAsync(ctx, token), token);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Keep listener alive on transient client errors
            }
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_disposed)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_sseClients.IsEmpty)
            {
                byte[] pingBytes = Encoding.UTF8.GetBytes(": keepalive\n\n");
                foreach (var kv in _sseClients)
                {
                    _ = WriteSseBytesAsync(kv.Value, pingBytes);
                }
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken token)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        AddCorsHeaders(res);

        if (string.Equals(req.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            res.StatusCode = 204;
            res.Close();
            return;
        }

        string path = req.Url?.AbsolutePath?.TrimEnd('/') ?? string.Empty;
        if (string.IsNullOrEmpty(path))
            path = "/";

        try
        {
            if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
            {
                if (path == "/" || path == "/health" || path == "/api/health")
                {
                    await WriteJsonAsync(res, 200, new
                    {
                        ok = true,
                        service = "ChaffSplitter Xeneon Discord Bridge",
                        version = "1.0.0",
                        port = _port,
                        clients = _sseClients.Count,
                        ipcConnected = _discordIpc.IsConnected
                    }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/state")
                {
                    await WriteJsonAsync(res, 200, BuildFullStateSnapshot()).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/events")
                {
                    await HandleSseConnectionAsync(res, token).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/guilds")
                {
                    var guilds = await _discordIpc.GetGuildsAsync(token).ConfigureAwait(false);
                    await WriteJsonAsync(res, 200, new { ok = true, guilds }).ConfigureAwait(false);
                    return;
                }

                if (path.StartsWith("/api/guilds/", StringComparison.Ordinal) && path.EndsWith("/channels", StringComparison.Ordinal))
                {
                    string[] segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    string guildId = segs.Length == 4 ? segs[2] : string.Empty;
                    var channels = await _discordIpc.GetGuildChannelsAsync(guildId, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, 200, new { ok = true, guildId, channels }).ConfigureAwait(false);
                    return;
                }

                if (path.StartsWith("/api/avatar/", StringComparison.Ordinal))
                {
                    await HandleAvatarProxyAsync(res, path, token).ConfigureAwait(false);
                    return;
                }
            }
            else if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                JsonElement body = await ReadJsonBodyAsync(req).ConfigureAwait(false);

                if (path == "/api/voice/mute")
                {
                    bool? mute = TryGetOptionalBool(body, "mute");
                    var (ok, m, d, err) = await _discordIpc.SetVoiceMuteAsync(mute, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, mute = m, deaf = d, error = err }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/voice/deafen")
                {
                    bool? deaf = TryGetOptionalBool(body, "deaf");
                    var (ok, m, d, err) = await _discordIpc.SetVoiceDeafenAsync(deaf, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, mute = m, deaf = d, error = err }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/voice/leave")
                {
                    var (ok, err) = await _discordIpc.SelectVoiceChannelAsync(null, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, error = err }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/voice/join")
                {
                    string channelId = GetOptionalString(body, "channelId");
                    var (ok, err) = await _discordIpc.SelectVoiceChannelAsync(channelId, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, error = err }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/voice/user-volume")
                {
                    string userId = GetOptionalString(body, "userId");
                    double? volume = TryGetOptionalDouble(body, "volume");
                    bool? mute = TryGetOptionalBool(body, "mute");
                    var (ok, err) = await _discordIpc.SetUserVoiceSettingsAsync(userId, volume, mute, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, error = err }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/text-channel/select")
                {
                    string channelId = GetOptionalString(body, "channelId");
                    string guildId = GetOptionalString(body, "guildId");
                    var (ok, err, snap) = await _discordIpc.SelectTextChannelAsync(channelId, guildId, token).ConfigureAwait(false);
                    if (ok && PersistSelectedTextChannelHandler != null)
                        PersistSelectedTextChannelHandler(snap.GuildId, snap.ChannelId);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, error = err, textChannel = snap }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/text-channel/focus")
                {
                    string channelId = GetOptionalString(body, "channelId");
                    bool ok = await _discordIpc.FocusTextChannelInDiscordAsync(channelId, token).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/transcript/clear")
                {
                    ClearTranscripts();
                    ClearTranscriptsHandler?.Invoke();
                    await WriteJsonAsync(res, 200, new { ok = true }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/discord/transcription")
                {
                    bool enabled = TryGetOptionalBool(body, "enabled") ?? !_settingsService.Current.EnableSecondaryTranscription;
                    if (SetDiscordTranscriptionHandler != null)
                        await SetDiscordTranscriptionHandler(enabled).ConfigureAwait(false);
                    await WriteJsonAsync(res, 200, new { ok = true, enabled }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/discord/reconnect")
                {
                    bool forceReauth = TryGetOptionalBool(body, "forceReauth") ?? false;
                    bool ok = TriggerDiscordConnectHandler != null
                        && await TriggerDiscordConnectHandler(forceReauth).ConfigureAwait(false);
                    await WriteJsonAsync(res, ok ? 200 : 400, new { ok, status = _discordIpc.StatusText }).ConfigureAwait(false);
                    return;
                }

                if (path == "/api/simulate")
                {
                    EmitSimulatedDiscordTranscript();
                    await WriteJsonAsync(res, 200, new { ok = true }).ConfigureAwait(false);
                    return;
                }
            }

            await WriteJsonAsync(res, 404, new { ok = false, error = "Not found", path }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message }).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task HandleSseConnectionAsync(HttpListenerResponse res, CancellationToken token)
    {
        res.StatusCode = 200;
        res.ContentType = "text/event-stream; charset=utf-8";
        res.Headers["Cache-Control"] = "no-cache";
        res.Headers["Connection"] = "keep-alive";
        res.Headers["X-Accel-Buffering"] = "no";
        res.SendChunked = true;

        var client = new SseClient(res);
        _sseClients[client.Id] = client;
        NotifyStatus();

        try
        {
            byte[] initPayload = FormatSseFrame("state", BuildFullStateSnapshot());
            await WriteSseBytesAsync(client, initPayload).ConfigureAwait(false);

            // Keep connection alive until server shuts down or client disconnects
            while (!client.Closed && !token.IsCancellationRequested && !_disposed)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            RemoveSseClient(client);
        }
    }

    private async Task HandleAvatarProxyAsync(HttpListenerResponse res, string path, CancellationToken token)
    {
        string[] segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length != 4)
        {
            res.StatusCode = 400;
            res.Close();
            return;
        }

        string userId = segs[2];
        string hash = segs[3].Replace(".png", string.Empty, StringComparison.OrdinalIgnoreCase);

        if (!SnowflakeRegex.IsMatch(userId) || !AvatarHashRegex.IsMatch(hash))
        {
            res.StatusCode = 400;
            res.Close();
            return;
        }

        string cacheKey = $"{userId}/{hash}";
        if (!_avatarCache.TryGetValue(cacheKey, out byte[]? pngBytes))
        {
            try
            {
                string cdnUrl = $"https://cdn.discordapp.com/avatars/{userId}/{hash}.png?size=64";
                using var resp = await AvatarHttp.GetAsync(cdnUrl, token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    res.StatusCode = 404;
                    res.Close();
                    return;
                }

                pngBytes = await resp.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                if (_avatarCache.Count >= MaxAvatarCacheEntries)
                    _avatarCache.Clear();
                _avatarCache[cacheKey] = pngBytes;
            }
            catch
            {
                res.StatusCode = 502;
                res.Close();
                return;
            }
        }

        res.StatusCode = 200;
        res.ContentType = "image/png";
        res.Headers["Cache-Control"] = "public, max-age=86400";
        res.ContentLength64 = pngBytes.Length;
        await res.OutputStream.WriteAsync(pngBytes, token).ConfigureAwait(false);
        res.Close();
    }

    private void EmitSimulatedDiscordTranscript()
    {
        (string Speaker, string Color, string Text, bool Prio, string Kw)[] samples =
        {
            ("Mako", "#5865F2", "Spinning up quantum now, meet at Seraphim Pad 04 in two minutes.", false, ""),
            ("Kestrel", "#57F287", "Break break! Contacts on radar, two heavy fighters dropping out of QT!", true, "CONTACT"),
            ("Viper", "#FEE75C", "Copy that, moving to Discord Squad 2 and muting music.", false, ""),
            ("Nova", "#EB459E", "Medbed is clear on the Carrack if anyone needs a respawn set.", true, "MED")
        };

        var s = samples[_simCounter++ % samples.Length];
        PublishCommMessage(new CommMessage
        {
            Channel = CommChannelKind.Secondary,
            SourceLabel = "DISC",
            SpeakerLabel = s.Speaker,
            SpeakerColorHex = s.Color,
            Text = s.Text,
            IsPriority = s.Prio,
            MatchedKeyword = s.Kw
        });
    }

    private object BuildFullStateSnapshot()
    {
        List<XeneonTranscriptItem> transcripts;
        lock (_transcriptLock)
            transcripts = _transcripts.ToList();

        return new
        {
            bridgeVersion = "1.0.0",
            uptimeSec = (long)(DateTime.UtcNow - _startedUtc).TotalSeconds,
            timestampUtc = DateTime.UtcNow,
            ipc = BuildIpcPayload(),
            whisper = BuildWhisperPayload(),
            voice = _discordIpc.GetVoiceSnapshot(),
            transcripts,
            textChannel = _discordIpc.GetTextSnapshot()
        };
    }

    private object BuildStatusPayload() => new
    {
        ipc = BuildIpcPayload(),
        whisper = BuildWhisperPayload()
    };

    private object BuildVoicePayload() => new
    {
        ipc = BuildIpcPayload(),
        voice = _discordIpc.GetVoiceSnapshot()
    };

    private object BuildIpcPayload() => new
    {
        connected = _discordIpc.IsConnected,
        statusText = _discordIpc.StatusText,
        userId = _discordIpc.AuthenticatedUserId,
        username = _discordIpc.AuthenticatedUsername,
        avatarHash = _discordIpc.AuthenticatedAvatarHash,
        grantedScopes = _discordIpc.GrantedScopes,
        canWriteVoice = _discordIpc.CanWriteVoice,
        canReadMessages = _discordIpc.CanReadMessages
    };

    private object BuildWhisperPayload() => new
    {
        ready = _whisperReady,
        usingGpu = _whisperGpu,
        statusText = _whisperStatus,
        discordTranscriptionEnabled = _settingsService.Current.EnableSecondaryTranscription,
        discordCaptureRunning = _discordCaptureRunning,
        discordCaptureStatus = _discordCaptureStatus,
        discordVuNorm = Math.Round(_discordVuNorm, 3),
        discordVuDb = Math.Round(_discordVuDb, 1),
        discordSpeechActive = _discordSpeechActive,
        modelTier = _settingsService.Current.ModelTier.ToString()
    };

    private void BroadcastEvent(string eventName, object payload)
    {
        if (_sseClients.IsEmpty || _disposed)
            return;

        byte[] frame = FormatSseFrame(eventName, payload);
        foreach (var kv in _sseClients)
        {
            _ = WriteSseBytesAsync(kv.Value, frame);
        }
    }

    private static byte[] FormatSseFrame(string eventName, object payload)
    {
        string json = JsonSerializer.Serialize(payload, JsonOpts);
        return Encoding.UTF8.GetBytes($"event: {eventName}\ndata: {json}\n\n");
    }

    private async Task WriteSseBytesAsync(SseClient client, byte[] bytes)
    {
        if (client.Closed)
            return;

        bool acquired = false;
        try
        {
            await client.WriteLock.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (client.Closed)
                return;

            await client.Output.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await client.Output.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            RemoveSseClient(client);
        }
        finally
        {
            if (acquired)
            {
                try { client.WriteLock.Release(); } catch { }
            }
        }
    }

    private void RemoveSseClient(SseClient client)
    {
        if (_sseClients.TryRemove(client.Id, out var removed))
        {
            removed.Dispose();
            NotifyStatus();
        }
    }

    private static void AddCorsHeaders(HttpListenerResponse res)
    {
        res.Headers["Access-Control-Allow-Origin"] = "*";
        res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
        res.Close();
    }

    private static async Task<JsonElement> ReadJsonBodyAsync(HttpListenerRequest req)
    {
        if (!req.HasEntityBody)
            return default;

        using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        string raw = await reader.ReadToEndAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return default;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }
        catch
        {
            return default;
        }
    }

    private static string GetOptionalString(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static bool? TryGetOptionalBool(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el))
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }

    private static double? TryGetOptionalDouble(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(prop, out var el) &&
            el.TryGetDouble(out double val))
        {
            return val;
        }
        return null;
    }

    private void NotifyStatus()
    {
        string suffix = _sseClients.Count > 0
            ? $" ({_sseClients.Count} widget{(_sseClients.Count == 1 ? "" : "s")} live)"
            : " (standby)";
        SetStatus($"Xeneon Bridge: http://127.0.0.1:{_port}{suffix}");
    }

    private void SetStatus(string text)
    {
        StatusText = text;
        StatusChanged?.Invoke(text, _sseClients.Count);
    }

    public void Dispose()
    {
        _disposed = true;
        _isRunning = false;
        try { _cts?.Cancel(); } catch { }

        foreach (var kv in _sseClients)
        {
            if (_sseClients.TryRemove(kv.Key, out var c))
                c.Dispose();
        }

        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
    }
}
