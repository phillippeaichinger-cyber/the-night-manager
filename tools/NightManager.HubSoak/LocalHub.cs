using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NightManager.Core.Security;

namespace NightManager.HubSoak;

/// <summary>
/// nm-hub started on this PC for a test: built with cargo from the hub's repository, bound to 127.0.0.1 on free
/// ports, with in-memory storage, a directory file holding one made-up credential and a key made for the run that
/// signs the test watcher's tokens. Nothing real is involved and nothing outside this PC is contacted.
/// </summary>
public sealed class LocalHub : IDisposable {
    public const string ProjectId = "nm-test-project";
    public const string ObservatoryId = "obsTest";
    public const string WatcherUid = "watcher1";

    private readonly string binary;
    private readonly string folder;
    private readonly RSA signingKey = RSA.Create(2048);
    private readonly string internalToken = RandomToken(40);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Action<string> say;
    private Process? process;

    private LocalHub(string binary, Action<string> say) {
        this.binary = binary;
        this.say = say;
        folder = Path.Combine(Path.GetTempPath(), "nm-hubtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Port = FreePort();
        AdminPort = FreePort();
        ApiCredential.TryParse($"nm2_{RandomToken(16)}_{RandomToken(43)}", out var credential);
        Credential = credential!;
        File.WriteAllText(Path.Combine(folder, "directory.json"), new JsonObject {
            ["credentials"] = new JsonObject { [Credential.KeyId] = new JsonObject { ["secret"] = Credential.Secret, ["observatoryId"] = ObservatoryId } },
            ["observatories"] = new JsonObject { [ObservatoryId] = new JsonObject { ["members"] = new JsonObject { [WatcherUid] = "owner" }, ["rigs"] = new JsonArray("Main") } },
        }.ToJsonString());
        var key = signingKey.ExportParameters(false);
        File.WriteAllText(Path.Combine(folder, "jwks.json"), new JsonObject {
            ["keys"] = new JsonArray(new JsonObject { ["kty"] = "RSA", ["alg"] = "RS256", ["use"] = "sig", ["kid"] = "test-kid-1", ["n"] = Base64Url(key.Modulus!), ["e"] = Base64Url(key.Exponent!) }),
        }.ToJsonString());
    }

    public int Port { get; }
    public int AdminPort { get; }
    /// <summary>A credential made for this run (never a real one), as the plugin holds it after pairing.</summary>
    public ApiCredential Credential { get; }
    public Uri Url => new($"ws://127.0.0.1:{Port}");
    public string LogPath => Path.Combine(folder, "hub.log");
    public int? ProcessId => process is { HasExited: false } p ? p.Id : null;
    public bool Running => process is { HasExited: false };

    /// <summary>Where the hub's repository is: <c>NIGHTMANAGER_HUB_REPO</c>, or a folder called nm-hub beside the nightmanager repository.</summary>
    public static string? FindRepo() {
        if (Environment.GetEnvironmentVariable("NIGHTMANAGER_HUB_REPO") is { Length: > 0 } named) {
            return File.Exists(Path.Combine(named, "Cargo.toml")) ? named : null;
        }
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() }) {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent) {
                var candidate = Path.Combine(dir.FullName, "nm-hub");
                if (File.Exists(Path.Combine(candidate, "Cargo.toml")) && Directory.Exists(Path.Combine(candidate, "crates", "nm-hub"))) {
                    return candidate;
                }
            }
        }
        return null;
    }

    private static string? FindCargo() {
        var names = OperatingSystem.IsWindows() ? new[] { "cargo.exe" } : ["cargo"];
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin"));
        return folders.SelectMany(f => names.Select(n => Path.Combine(f, n))).FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Builds the hub (cargo, a no-op when it is up to date) and starts it. Null with the reason when this machine
    /// can't: no hub repository, no cargo, or the build failed. Tests then skip instead of failing.
    /// </summary>
    public static LocalHub? TryStart(out string? whyNot, Action<string>? log = null) {
        var say = log ?? (_ => { });
        if (FindRepo() is not { } repo) {
            whyNot = "the nm-hub repository was not found (set NIGHTMANAGER_HUB_REPO, or put it beside the nightmanager repository)";
            return null;
        }
        if (FindCargo() is not { } cargo) {
            whyNot = "cargo (Rust) is not installed, so nm-hub can't be built";
            return null;
        }
        try {
            say($"Building nm-hub in {repo} ...");
            using var build = Process.Start(new ProcessStartInfo(cargo, "build -p nm-hub --quiet") {
                WorkingDirectory = repo, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
            })!;
            var errors = build.StandardError.ReadToEndAsync();
            build.StandardOutput.ReadToEnd();
            if (!build.WaitForExit(TimeSpan.FromMinutes(20)) || build.ExitCode != 0) {
                try { build.Kill(entireProcessTree: true); } catch (Exception) { }
                whyNot = "cargo could not build nm-hub: " + Tail(errors.IsCompleted ? errors.Result : "", 600);
                return null;
            }
            var binary = Path.Combine(repo, "target", "debug", OperatingSystem.IsWindows() ? "nm-hub.exe" : "nm-hub");
            if (!File.Exists(binary)) {
                whyNot = $"the built hub was not found at {binary}";
                return null;
            }
            var hub = new LocalHub(binary, say);
            try {
                hub.Start();
            } catch (Exception) {
                hub.Dispose();
                throw;
            }
            whyNot = null;
            return hub;
        } catch (Exception ex) {
            whyNot = "the local hub could not be started: " + ex.Message;
            return null;
        }
    }

    /// <summary>Starts the hub process (again, after <see cref="Stop"/>): same ports, same credential, empty memory.</summary>
    public void Start() {
        if (Running) {
            return;
        }
        var info = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
        // Only what this run sets: a stray NM_HUB_* variable of the developer's must not reach it (it refuses unknown ones).
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("NM_HUB_", StringComparison.OrdinalIgnoreCase)).ToList()) {
            info.Environment.Remove(name);
        }
        info.Environment["NM_HUB_BIND"] = $"127.0.0.1:{Port}";
        info.Environment["NM_HUB_ADMIN_BIND"] = $"127.0.0.1:{AdminPort}";
        info.Environment["NM_HUB_DIRECTORY_FILE"] = Path.Combine(folder, "directory.json");
        info.Environment["NM_HUB_JWK_FILE"] = Path.Combine(folder, "jwks.json");
        info.Environment["NM_HUB_FIREBASE_PROJECT_ID"] = ProjectId;
        info.Environment["NM_HUB_INTERNAL_TOKEN"] = internalToken;
        info.Environment["NM_HUB_LOG_FORMAT"] = "text";
        info.Environment["NM_HUB_SHUTDOWN_RETRY_MS"] = "500";
        info.Environment["NM_HUB_SHUTDOWN_JITTER_MS"] = "1000";
        info.Environment["NM_HUB_SHUTDOWN_GRACE_MS"] = "500";
        var started = Process.Start(info)!;
        var logFile = new StreamWriter(new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        void Pump(StreamReader reader) => _ = Task.Run(async () => {
            try {
                while (await reader.ReadLineAsync() is { } line) {
                    lock (logFile) logFile.WriteLine(line);
                }
            } catch (Exception) {
            }
        });
        Pump(started.StandardOutput);
        Pump(started.StandardError);
        process = started;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true) {
            if (started.HasExited) {
                throw new InvalidOperationException($"nm-hub stopped at once (exit {started.ExitCode}): {Tail(SafeRead(LogPath), 600)}");
            }
            try {
                using var response = http.GetAsync($"http://127.0.0.1:{AdminPort}/healthz").GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode) {
                    break;
                }
            } catch (Exception) when (DateTime.UtcNow < deadline) {
            }
            if (DateTime.UtcNow >= deadline) {
                Stop(graceful: false);
                throw new TimeoutException("nm-hub did not answer /healthz within 30 s");
            }
            Thread.Sleep(50);
        }
        say($"nm-hub running (pid {started.Id}) on 127.0.0.1:{Port}, admin {AdminPort}");
    }

    /// <summary>Stops the hub this object started (by its process id, nothing else). Graceful: SIGTERM, so it says "bye" first.</summary>
    public void Stop(bool graceful = true) {
        var running = process;
        process = null;
        if (running is null) {
            return;
        }
        try {
            if (!running.HasExited) {
                if (graceful && !OperatingSystem.IsWindows()) {
                    using var term = Process.Start(new ProcessStartInfo("kill", $"-TERM {running.Id}") { UseShellExecute = false });
                    term?.WaitForExit(2000);
                    if (!running.WaitForExit(5000)) {
                        running.Kill();
                    }
                } else {
                    running.Kill();
                }
                running.WaitForExit(5000);
            }
        } catch (Exception) {
        } finally {
            running.Dispose();
        }
    }

    /// <summary>A Firebase-style ID token for the test watcher, signed with this run's key (the hub checks it offline).</summary>
    public string MintToken(string uid = WatcherUid, int ttlSeconds = 3600) {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT","kid":"test-kid-1"}"""));
        var claims = Base64Url(Encoding.UTF8.GetBytes(new JsonObject {
            ["iss"] = $"https://securetoken.google.com/{ProjectId}", ["aud"] = ProjectId, ["sub"] = uid, ["user_id"] = uid,
            ["iat"] = now - 10, ["auth_time"] = now - 100, ["exp"] = now + ttlSeconds,
        }.ToJsonString()));
        var signature = signingKey.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{claims}.{Base64Url(signature)}";
    }

    /// <summary>The backend's side: hands the hub a command for a rig (<c>POST /internal/v1/commands</c> on the admin listener).</summary>
    public async Task<(int Status, string Body)> IssueCommandAsync(string rig, string id, string type, int ttlSeconds = 120, long? expMs = null, JsonObject? args = null) {
        var body = new JsonObject { ["id"] = id, ["obs"] = ObservatoryId, ["rig"] = rig, ["type"] = type, ["issuedBy"] = "soak@example.org" };
        if (expMs is { } exp) body["exp"] = exp; else body["ttl_s"] = ttlSeconds;
        if (args is not null) body["args"] = args;
        return await AdminAsync(HttpMethod.Post, "/internal/v1/commands", body.ToJsonString());
    }

    public async Task<JsonObject?> CommandAsync(string rig, string id) {
        var (status, body) = await AdminAsync(HttpMethod.Get, $"/internal/v1/commands/{ObservatoryId}/{rig}/{id}");
        return status == 200 ? JsonNode.Parse(body) as JsonObject : null;
    }

    /// <summary>The rig's merged state as the hub holds it (<c>seq</c>, <c>online</c>, <c>d</c>).</summary>
    public async Task<JsonObject?> StateAsync(string rig) {
        var (status, body) = await AdminAsync(HttpMethod.Get, $"/internal/v1/state/{ObservatoryId}/{rig}");
        return status == 200 ? JsonNode.Parse(body) as JsonObject : null;
    }

    public async Task<string> MetricsAsync() => (await AdminAsync(HttpMethod.Get, "/metrics")).Body;

    public async Task<(int Status, string Body)> AdminAsync(HttpMethod method, string path, string? json = null) {
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{AdminPort}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", internalToken);
        if (json is not null) {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        using var response = await http.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public void Dispose() {
        Stop(graceful: false);
        http.Dispose();
        signingKey.Dispose();
        try {
            Directory.Delete(folder, recursive: true);
        } catch (Exception) {
        }
    }

    private static int FreePort() {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string RandomToken(int length) {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(length, 0, (span, _) => {
            for (var i = 0; i < span.Length; i++) span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        });
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Tail(string text, int max) => text.Length <= max ? text : text[^max..];
    private static string SafeRead(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        } catch (Exception) {
            return "";
        }
    }

    /// <summary>Refuses anything that isn't this machine: the soak never talks to a real hub.</summary>
    public static bool IsLoopback(Uri uri) => uri.IsLoopback;
}
