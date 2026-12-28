using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightManager.Core.Logging;

namespace NightManager.Core.Live;

/// <summary>What the backend hands a rig for the live lane (<c>POST /v2/live/session</c>).</summary>
public sealed record LiveSession {
    public required string CustomToken { get; init; }
    public required string DatabaseUrl { get; init; }
    public required string ApiKey { get; init; }
    public string? Uid { get; init; }
}

/// <summary>
/// The server's answer to <c>POST /v2/live/session</c>: the session, or the HTTP status (0 = no answer) and the
/// Retry-After it sent, so a refusal (429) can be waited out (<see cref="LiveSessionBackoff"/>).
/// </summary>
public sealed record LiveSessionAnswer(LiveSession? Session, int StatusCode, TimeSpan? RetryAfter = null) {
    public bool IsRefused => StatusCode == 429;
}

/// <summary>
/// The plugin's end of the live lane (Firebase Realtime Database over its REST and streaming API; there's no
/// .NET SDK). Holds two streams open: <c>watchers/{obs}</c> (is anyone looking?) and <c>nudge/{obs}/{rig}</c>
/// (a command is waiting), and writes <c>live/{obs}/{rig}</c> while someone watches. Reconnects with backoff and
/// renews its token before it expires; the rest of the plugin works the same if the lane is down.
/// </summary>
public sealed class LiveLink : IDisposable, ILiveSink {
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(50);

    /// <summary>Firebase sends a keep-alive line about every 30 s: a stream silent for longer has died without closing
    /// (a VPN or router dropping it), and is opened again. Until then commands waited for the 2-minute safety net.</summary>
    internal TimeSpan StreamIdleLimit { get; set; } = TimeSpan.FromSeconds(90);

    private readonly HttpClient http;
    private readonly Func<CancellationToken, Task<LiveSessionAnswer>> sessionProvider;
    private readonly LiveSessionBackoff sessionBackoff;
    private readonly INmLog log;
    private readonly TimeProvider time;
    private readonly object gate = new();
    private readonly HashSet<string> watchers = new(StringComparer.Ordinal);

    private LiveSession? session;
    private string? idToken;
    private string? refreshToken;
    private DateTimeOffset tokenAt = DateTimeOffset.MinValue;
    private long lastNudgeAt;
    private bool watchersConnected;
    private bool nudgeConnected;

    /// <summary>For a provider that only says "a session" or "none": every "none" counts as a failure (not a refusal).</summary>
    public LiveLink(Func<CancellationToken, Task<LiveSession?>> sessionProvider, INmLog? log = null, HttpMessageHandler? handler = null, TimeProvider? time = null)
        : this(async token => await sessionProvider(token).ConfigureAwait(false) is { } session ? new LiveSessionAnswer(session, 200) : new LiveSessionAnswer(null, 0),
            log, handler, time) {
    }

    public LiveLink(Func<CancellationToken, Task<LiveSessionAnswer>> sessionProvider, INmLog? log = null, HttpMessageHandler? handler = null, TimeProvider? time = null,
        LiveSessionBackoff? sessionBackoff = null) {
        this.sessionProvider = sessionProvider;
        this.sessionBackoff = sessionBackoff ?? new LiveSessionBackoff();
        this.log = log ?? NullLog.Instance;
        this.time = time ?? TimeProvider.System;
        http = handler is null ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan } : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Someone has the app open on this observatory.</summary>
    public event EventHandler<bool>? WatchedChanged;

    /// <summary>A phone started watching (the first, or another one): it gets the recent guide steps.</summary>
    public event EventHandler? WatcherJoined;

    /// <summary>The backend asked this rig to check in now (a command is waiting).</summary>
    public event EventHandler? Nudged;

    public bool IsWatched {
        get { lock (gate) { return watchers.Count > 0; } }
    }

    /// <summary>Both streams are up: commands will arrive by nudge, so check-ins needn't look for them.</summary>
    public bool IsConnected {
        get { lock (gate) { return watchersConnected && nudgeConnected; } }
    }

    public string? ObservatoryId { get; private set; }
    public string? RigId { get; private set; }

    /// <summary>Runs until cancelled: keeps both streams open, reconnecting with backoff.</summary>
    public async Task RunAsync(string observatoryId, string rigId, CancellationToken token) {
        ObservatoryId = observatoryId;
        RigId = rigId;
        var watchersTask = KeepStreaming($"watchers/{observatoryId}", OnWatchersEvent, connected => SetConnected(watchers: connected), token);
        var nudgeTask = KeepStreaming($"nudge/{observatoryId}/{rigId}", OnNudgeEvent, connected => SetConnected(nudge: connected), token);
        await Task.WhenAll(watchersTask, nudgeTask).ConfigureAwait(false);
    }

    /// <summary>Merges these fields into <c>live/{obs}/{rig}</c>. False when the lane is down (nothing is retried).</summary>
    public Task<bool> PublishAsync(JsonObject fields, CancellationToken token) =>
        ObservatoryId is null || RigId is null ? Task.FromResult(false) : PatchAsync($"live/{ObservatoryId}/{RigId}", fields, token);

    /// <summary>As a live destination: every update is merged the same way (a full one simply carries every section).</summary>
    Task<bool> ILiveSink.SendAsync(JsonObject update, bool full, CancellationToken token) => PublishAsync(update, token);

    /// <summary>Merges these fields into <c>night/{obs}/{rig}</c> (the night's guide steps in ten-minute blocks; null removes a block).</summary>
    public Task<bool> PublishNightAsync(JsonObject fields, CancellationToken token) =>
        ObservatoryId is null || RigId is null ? Task.FromResult(false) : PatchAsync($"night/{ObservatoryId}/{RigId}", fields, token);

    private int nightListRefusedSaid;

    /// <summary>The block keys under <c>night/{obs}/{rig}</c> (a shallow read: keys only), or null when the lane is down.</summary>
    public async Task<IReadOnlyList<string>?> NightKeysAsync(CancellationToken token) {
        if (ObservatoryId is null || RigId is null) {
            return null;
        }
        try {
            var auth = await EnsureTokenAsync(token).ConfigureAwait(false);
            if (auth is null || session is null) {
                return null;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await http.GetAsync(Url($"night/{ObservatoryId}/{RigId}", auth, "shallow=true"), timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) {
                    // Said once for this lane: without the list no night block is sent, and nothing else shows it.
                    if (Interlocked.Exchange(ref nightListRefusedSaid, 1) == 0) {
                        log.Warning($"The night's guiding can't be sent to the cloud: the server refused the list of what it already has (HTTP {(int)response.StatusCode}). "
                            + "The live view still works; the whole-night guiding chart will only show the last part of the night.");
                    }
                    // 401 may be a token gone stale: a new one next time. 403 is the server's rules: a new token changes nothing.
                    if (response.StatusCode is HttpStatusCode.Unauthorized) {
                        ExpireToken();
                    }
                }
                return null;
            }
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return JsonNode.Parse(body) is JsonObject keys ? keys.Select(k => k.Key).ToList() : [];
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            return null;
        } catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException) {
            log.Debug($"Night blocks not listed: {ex.Message}");
            return null;
        }
    }

    private async Task<bool> PatchAsync(string path, JsonObject fields, CancellationToken token) {
        try {
            var auth = await EnsureTokenAsync(token).ConfigureAwait(false);
            if (auth is null || session is null) {
                return false;
            }
            using var request = new HttpRequestMessage(HttpMethod.Patch, Url(path, auth, "print=silent")) {
                Content = new StringContent(fields.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) {
                ExpireToken();
            }
            return response.IsSuccessStatusCode;
        } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            return false;
        } catch (HttpRequestException ex) {
            log.Debug($"Live publish failed: {ex.Message}");
            return false;
        }
    }

    public void Dispose() => http.Dispose();

    // MARK: Streams

    private async Task KeepStreaming(string path, Action<string, JsonNode?> onEvent, Action<bool> connected, CancellationToken token) {
        var backoff = TimeSpan.FromSeconds(2);
        while (!token.IsCancellationRequested) {
            try {
                var auth = await EnsureTokenAsync(token).ConfigureAwait(false);
                if (auth is not null) {
                    await StreamOnce(path, auth, onEvent, connected, token).ConfigureAwait(false);
                    backoff = TimeSpan.FromSeconds(2);
                }
            } catch (OperationCanceledException) when (token.IsCancellationRequested) {
                break;
            } catch (Exception ex) {
                log.Debug($"Live stream {path} dropped: {ex.Message}");
            }
            connected(false);
            try {
                await Task.Delay(backoff, time, token).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                break;
            }
            backoff = TimeSpan.FromSeconds(Math.Min(120, backoff.TotalSeconds * 2));
        }
        connected(false);
    }

    /// <summary>One streaming connection (server-sent events) until it ends, the token expires or rules deny it.</summary>
    private async Task StreamOnce(string path, string auth, Action<string, JsonNode?> onEvent, Action<bool> connected, CancellationToken token) {
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(path, auth));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) {
                ExpireToken();
            }
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
        }
        connected(true);
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? eventName = null;
        var data = new StringBuilder();
        var renewAt = tokenAt + TokenLifetime;
        while (!token.IsCancellationRequested) {
            if (time.GetUtcNow() >= renewAt) {
                return; // reconnect with a fresh token
            }
            string? line;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                idle.CancelAfter(StreamIdleLimit);
                try {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                    log.Debug($"Live stream {path} silent for {StreamIdleLimit.TotalSeconds:0} s: opening it again");
                    return;
                }
            }
            if (line is null) {
                return;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal)) {
                eventName = line[6..].Trim();
            } else if (line.StartsWith("data:", StringComparison.Ordinal)) {
                data.Append(line[5..].Trim());
            } else if (line.Length == 0 && eventName is not null) {
                var name = eventName;
                var payload = data.ToString();
                eventName = null;
                data.Clear();
                switch (name) {
                    case "put":
                    case "patch":
                        var node = payload.Length == 0 || payload == "null" ? null : JsonNode.Parse(payload);
                        onEvent(name, node);
                        break;
                    case "auth_revoked":
                        ExpireToken();
                        return;
                    case "cancel":
                        throw new HttpRequestException($"Stream {path} cancelled: {payload}");
                }
            }
        }
    }

    /// <summary>watchers/{obs}: the full map first ("put" at "/"), then single changes ("put" at "/{uid}").</summary>
    internal void OnWatchersEvent(string kind, JsonNode? message) {
        var path = message?["path"]?.GetValue<string>() ?? "/";
        var data = message?["data"];
        bool before, after, joined = false;
        lock (gate) {
            before = watchers.Count > 0;
            var known = new HashSet<string>(watchers, StringComparer.Ordinal);
            if (path == "/") {
                if (kind == "put") {
                    watchers.Clear();
                }
                if (data is JsonObject all) {
                    foreach (var (uid, value) in all) {
                        if (value is null) watchers.Remove(uid); else watchers.Add(uid);
                    }
                }
            } else {
                var uid = path.Trim('/').Split('/')[0];
                if (path.Trim('/').Contains('/')) {
                    watchers.Add(uid); // a field of a watcher changed (its "at")
                } else if (data is null) {
                    watchers.Remove(uid);
                } else {
                    watchers.Add(uid);
                }
            }
            after = watchers.Count > 0;
            joined = watchers.Any(uid => !known.Contains(uid));
        }
        if (before != after) {
            WatchedChanged?.Invoke(this, after);
        }
        if (joined) {
            WatcherJoined?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>nudge/{obs}/{rig}: {at, reason}. The first message is the last nudge ever sent: only newer ones count.</summary>
    internal void OnNudgeEvent(string kind, JsonNode? message) {
        var data = message?["data"];
        var at = data?["at"]?.GetValue<long>() ?? (message?["path"]?.GetValue<string>() == "/at" ? data?.GetValue<long>() ?? 0 : 0);
        if (at <= 0) {
            return;
        }
        bool fire;
        lock (gate) {
            fire = lastNudgeAt != 0 && at > lastNudgeAt;
            if (lastNudgeAt == 0 && at > time.GetUtcNow().ToUnixTimeMilliseconds() - 60_000) {
                fire = true; // a command issued while we were (re)connecting
            }
            lastNudgeAt = Math.Max(lastNudgeAt, at);
        }
        if (fire) {
            Nudged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetConnected(bool? watchers = null, bool? nudge = null) {
        bool lostWatchers;
        lock (gate) {
            if (watchers is { } w) watchersConnected = w;
            if (nudge is { } n) nudgeConnected = n;
            // While the watchers stream is down nobody is known to watch: stop streaming telemetry.
            lostWatchers = watchers == false && this.watchers.Count > 0;
            if (lostWatchers) this.watchers.Clear();
        }
        if (lostWatchers) {
            WatchedChanged?.Invoke(this, false);
        }
    }

    // MARK: Auth

    private string Url(string path, string auth, string? extra = null) {
        var baseUrl = session!.DatabaseUrl.TrimEnd('/');
        return $"{baseUrl}/{path}.json?auth={Uri.EscapeDataString(auth)}" + (extra is null ? "" : "&" + extra);
    }

    private void ExpireToken() {
        lock (gate) {
            tokenAt = DateTimeOffset.MinValue;
            idToken = null;
        }
    }

    private readonly SemaphoreSlim tokenGate = new(1, 1);

    /// <summary>A valid ID token for the rig's live identity: renewed with the refresh token, or a new session.</summary>
    private async Task<string?> EnsureTokenAsync(CancellationToken token) {
        lock (gate) {
            if (idToken is not null && time.GetUtcNow() - tokenAt < TokenLifetime) {
                return idToken;
            }
        }
        await tokenGate.WaitAsync(token).ConfigureAwait(false);
        try {
            lock (gate) {
                if (idToken is not null && time.GetUtcNow() - tokenAt < TokenLifetime) {
                    return idToken;
                }
            }
            if (session is not null && refreshToken is not null && await RefreshAsync(token).ConfigureAwait(false)) {
                return idToken;
            }
            // One session request at a time for every caller, and none while waiting out a refusal or failure.
            if (!sessionBackoff.MayAsk(time.GetUtcNow())) {
                return null;
            }
            string? fresh, renewal;
            try {
                var answer = await sessionProvider(token).ConfigureAwait(false);
                session = answer.Session;
                if (session is null) {
                    SessionNotGiven(answer);
                    return null;
                }
                var body = JsonSerializer.Serialize(new { token = session.CustomToken, returnSecureToken = true });
                using var response = await http.PostAsync(
                    $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithCustomToken?key={Uri.EscapeDataString(session.ApiKey)}",
                    new StringContent(body, Encoding.UTF8, "application/json"), token).ConfigureAwait(false);
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                fresh = StringField(json, "idToken");
                renewal = StringField(json, "refreshToken");
                if (!response.IsSuccessStatusCode || fresh is null) {
                    // The next try asks for a new session too: wait as after any failure.
                    sessionBackoff.Failed(time.GetUtcNow());
                    log.Warning($"Live lane sign-in failed ({(int)response.StatusCode}).");
                    return null;
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                // The server may already have issued (and counted) a session: whatever failed after the request
                // (no answer from the sign-in, a page that isn't JSON), the next caller waits like after any failure.
                // The exception still goes to the caller, as before.
                sessionBackoff.Failed(time.GetUtcNow());
                throw;
            }
            if (sessionBackoff.Refusing) {
                log.Info("Live lane: the server accepted the session again.");
            }
            sessionBackoff.Succeeded();
            lock (gate) {
                idToken = fresh;
                refreshToken = renewal;
                tokenAt = time.GetUtcNow();
                return idToken;
            }
        } finally {
            tokenGate.Release();
        }
    }

    /// <summary>
    /// No session: wait before asking again. A refusal is logged once, with when the lane tries again; refusals after
    /// it (until a session arrives) and other failures only in the debug log.
    /// </summary>
    private void SessionNotGiven(LiveSessionAnswer answer) {
        var now = time.GetUtcNow();
        if (answer.IsRefused) {
            var first = !sessionBackoff.Refusing;
            var wait = sessionBackoff.Refused(now, answer.RetryAfter);
            var message = $"Live lane: the server refused a new session for now (too many requests). Trying again in {Describe(wait)}, at {(now + wait):HH:mm} UTC.";
            if (first) log.Info(message); else log.Debug(message);
        } else {
            var wait = sessionBackoff.Failed(now);
            log.Debug($"Live lane session not given ({answer.StatusCode}); trying again in {Describe(wait)}.");
        }
    }

    /// <summary>A text field of the sign-in answer, or null when it is missing or not text.</summary>
    private static string? StringField(JsonNode? json, string name) =>
        json is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    private static string Describe(TimeSpan wait) =>
        wait >= TimeSpan.FromMinutes(1) ? $"{Math.Ceiling(wait.TotalMinutes):0} min" : $"{Math.Ceiling(wait.TotalSeconds):0} s";

    private async Task<bool> RefreshAsync(CancellationToken token) {
        try {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken! });
            using var response = await http.PostAsync($"https://securetoken.googleapis.com/v1/token?key={Uri.EscapeDataString(session!.ApiKey)}", content, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                return false;
            }
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            var fresh = json?["id_token"]?.GetValue<string>();
            if (fresh is null) {
                return false;
            }
            lock (gate) {
                idToken = fresh;
                refreshToken = json?["refresh_token"]?.GetValue<string>() ?? refreshToken;
                tokenAt = time.GetUtcNow();
            }
            return true;
        } catch (HttpRequestException) {
            return false;
        }
    }
}
