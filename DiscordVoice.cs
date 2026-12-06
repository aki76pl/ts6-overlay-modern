using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static TS6Overlay.L;

namespace TS6Overlay;

/// <summary>
/// Kanał głosowy i powiadomienia z Discorda przez lokalne RPC (\\.\pipe\discord-ipc-N).
/// Wymaga własnej aplikacji z discord.com/developers (Application ID + Client Secret) i jednorazowej zgody w Discordzie.
/// Discord udostępnia te dane tylko właścicielowi aplikacji i osobom dodanym do jej zespołu (App Testers).
/// Zdarzenia są wywoływane z wątku tła — UI musi je przerzucić na Dispatcher.
/// </summary>
public sealed class DiscordVoice : IDisposable
{
    /// <summary>Identyfikator „serwera” Discorda w nakładce (ConnectionId TS są dodatnie).</summary>
    public const int ConnectionId = -1;
    public const string UidPrefix = "discord:";
    const string RedirectUri = "http://localhost";
    static readonly string[] Scopes = ["rpc", "rpc.voice.read", "rpc.notifications.read", "identify"];
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    readonly Config _cfg;
    readonly object _lock = new();
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> _waiting = new();
    readonly Dictionary<string, Member> _members = new();
    NamedPipeClientStream? _pipe;
    readonly SemaphoreSlim _write = new(1, 1);
    CancellationTokenSource? _cts;
    Task? _loop;
    string _myId = "", _channelId = "", _channelName = "", _guildName = "";
    bool _wantsAuthorize, _halt;

    sealed class Member
    {
        public string Id = "", Name = "";
        public bool Talking, Muted, Deaf;
    }

    public event Action? Changed;
    public event Action<Notice>? Notice;
    public string Status { get; private set; } = "";
    public bool Connected { get; private set; }

    public DiscordVoice(Config cfg) => _cfg = cfg;

    bool Wanted => (_cfg.DiscordVoiceEnabled || _cfg.DiscordMessagesEnabled) && _cfg.DiscordAppId.Trim() != "";

    /// <summary>Uruchamia lub zatrzymuje połączenie zgodnie z ustawieniami (wątek UI).</summary>
    public void Apply()
    {
        var features = (_cfg.DiscordVoiceEnabled, _cfg.DiscordMessagesEnabled, _cfg.DiscordAppId.Trim());
        bool running = _loop is { IsCompleted: false } && _cts is { IsCancellationRequested: false };
        // Inne subskrypcje (np. włączono wiadomości) wymagają nowego połączenia.
        if (running && Wanted && features != _features) { Stop(); running = false; }
        if (Wanted && !running)
        {
            _halt = false;
            _features = features;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var previous = _loop;
            // Nowa sesja startuje dopiero po zakończeniu poprzedniej — inaczej stara mogłaby zamknąć nowe połączenie.
            _loop = Task.Run(async () =>
            {
                if (previous != null) try { await previous; } catch { }
                await RunAsync(token);
            });
        }
        else if (!Wanted && running) Stop();
        if (!Wanted) Status = _cfg.DiscordAppId.Trim() == "" ? T("Podaj Application ID.") : T("Wyłączone.");
    }

    (bool, bool, string) _features;

    /// <summary>Przycisk „Połącz z Discordem”: wymusza okno zgody w Discordzie (np. po zmianie uprawnień).</summary>
    public void Authorize()
    {
        _cfg.DiscordAccessToken = "";
        _cfg.DiscordRefreshToken = "";
        _cfg.Save();
        _wantsAuthorize = true;
        Stop();
        Apply();
    }

    /// <summary>Zapomina zapisany dostęp do konta Discord.</summary>
    public void Forget()
    {
        _cfg.DiscordAccessToken = "";
        _cfg.DiscordRefreshToken = "";
        _cfg.DiscordTokenExpires = DateTime.MinValue;
        _cfg.Save();
        Stop();
        Status = T("Dostęp do Discorda usunięty.");
    }

    void Stop()
    {
        _cts?.Cancel();
        Connected = false;
        ClosePipe();   // przerywa czekanie na dane z Discorda
        ResetChannel();
        Changed?.Invoke();
    }

    /// <summary>Kanał głosowy Discorda jako dodatkowy „serwer” w nakładce; null = nie jesteś na kanale.</summary>
    public ServerView? View()
    {
        if (!_cfg.DiscordVoiceEnabled) return null;
        lock (_lock)
        {
            if (_channelId == "") return null;
            var list = _members.Values
                .Where(m => m.Id == _myId || !_cfg.IsIgnored(UidPrefix + m.Id))
                .Select(ToClient)
                .OrderBy(c => c.Nickname, StringComparer.CurrentCultureIgnoreCase).ToList();
            var me = _members.GetValueOrDefault(_myId);
            string server = _guildName != "" ? "Discord · " + _guildName : "Discord";
            return new ServerView(ConnectionId, server, _channelName, list, IdOf(_myId),
                me?.Muted ?? false, me?.Deaf ?? false, new List<ChannelView>(), false);
        }
    }

    static int IdOf(string id) => ulong.TryParse(id, out var v) ? (int)(v % int.MaxValue) + 1 : id.GetHashCode() & int.MaxValue;

    static ClientInfo ToClient(Member m) => new()
    {
        Id = IdOf(m.Id), Uid = UidPrefix + m.Id, Nickname = m.Name, Talking = m.Talking, InputMuted = m.Muted, OutputMuted = m.Deaf,
    };

    // ---------- pętla połączenia ----------

    async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SessionAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) break;
                if (Status == "" || Connected) Status = T("Błąd Discorda: {0}", ex.Message);
            }
            if (ct.IsCancellationRequested) break;   // Stop() już posprzątał
            Connected = false;
            ClosePipe();
            ResetChannel();
            Changed?.Invoke();
            // Bez zgody / sekretu nie ma sensu łączyć się co 15 s — czekamy na przycisk w ustawieniach.
            if (_halt) { _halt = false; break; }
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch { break; }
        }
    }

    async Task SessionAsync(CancellationToken ct)
    {
        if (!Open())
        {
            Status = T("Nie znaleziono uruchomionego Discorda (aplikacji na komputerze).");
            return;
        }
        var reader = Task.Run(() => ReadLoop(ct), ct);

        if (!await LoginAsync(ct)) { ClosePipe(); await reader.ContinueWith(_ => { }); return; }
        Connected = true;

        if (_cfg.DiscordVoiceEnabled)
        {
            await Command("SUBSCRIBE", new JsonObject(), "VOICE_CHANNEL_SELECT");
            var selected = await Command("GET_SELECTED_VOICE_CHANNEL", new JsonObject());
            await SelectChannelAsync(selected?["data"] as JsonObject);
        }
        if (_cfg.DiscordMessagesEnabled)
            await Command("SUBSCRIBE", new JsonObject(), "NOTIFICATION_CREATE");
        Status = _channelName != "" ? T("Połączono z Discordem — kanał: {0}", _channelName) : T("Połączono z Discordem.");
        Changed?.Invoke();
        await reader;   // kończy się, gdy Discord zamknie połączenie
    }

    async Task<bool> LoginAsync(CancellationToken ct)
    {
        string secret = Unprotect(_cfg.DiscordClientSecret);
        if (secret == "") { Status = T("Podaj Client Secret aplikacji Discord."); _halt = true; return false; }

        string token = Unprotect(_cfg.DiscordAccessToken);
        if (token != "" && _cfg.DiscordTokenExpires < DateTime.UtcNow.AddMinutes(5))
        {
            token = await RefreshAsync(secret) ?? "";
        }
        if (token != "" && await AuthenticateAsync(token)) return true;

        string? refreshed = Unprotect(_cfg.DiscordRefreshToken) != "" ? await RefreshAsync(secret) : null;
        if (refreshed != null && await AuthenticateAsync(refreshed)) return true;

        // Okno zgody w Discordzie pokazujemy tylko na wyraźne żądanie (przycisk), nie przy każdym starcie programu.
        if (!_wantsAuthorize)
        {
            Status = T("Kliknij „Połącz z Discordem” i zatwierdź dostęp w oknie Discorda.");
            _halt = true;
            return false;
        }
        _wantsAuthorize = false;
        Status = T("Zatwierdź dostęp w oknie Discorda…");
        Changed?.Invoke();
        JsonNode? auth;
        try
        {
            auth = await Command("AUTHORIZE", new JsonObject
            {
                ["client_id"] = _cfg.DiscordAppId.Trim(),
                ["scopes"] = new JsonArray(Scopes.Select(s => (JsonNode)s!).ToArray()),
            }, timeout: TimeSpan.FromMinutes(3));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            Status = T("Discord nie dał dostępu: {0}", ex.Message);
            _halt = true;
            return false;
        }
        string code = auth?["data"]?["code"]?.GetValue<string>() ?? "";
        if (code == "") { Status = T("Discord nie zwrócił kodu dostępu."); _halt = true; return false; }
        var fresh = await ExchangeAsync(new()
        {
            ["client_id"] = _cfg.DiscordAppId.Trim(), ["client_secret"] = secret,
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = RedirectUri,
        });
        if (fresh != null && await AuthenticateAsync(fresh)) return true;
        _halt = true;
        return false;
    }

    async Task<bool> AuthenticateAsync(string token)
    {
        try
        {
            var r = await Command("AUTHENTICATE", new JsonObject { ["access_token"] = token });
            _myId = r?["data"]?["user"]?["id"]?.GetValue<string>() ?? "";
            return _myId != "";
        }
        catch (IOException) { return false; }   // token wygasł lub cofnięto dostęp
    }

    async Task<string?> RefreshAsync(string secret) => await ExchangeAsync(new()
    {
        ["client_id"] = _cfg.DiscordAppId.Trim(), ["client_secret"] = secret,
        ["grant_type"] = "refresh_token", ["refresh_token"] = Unprotect(_cfg.DiscordRefreshToken),
    });

    /// <summary>Wymiana kodu / odświeżenie tokenu w API Discorda; zapisuje tokeny (zaszyfrowane DPAPI).</summary>
    async Task<string?> ExchangeAsync(Dictionary<string, string> form)
    {
        try
        {
            using var resp = await Http.PostAsync("https://discord.com/api/oauth2/token", new FormUrlEncodedContent(form));
            var body = await resp.Content.ReadAsStringAsync();
            var json = JsonNode.Parse(body);
            if (!resp.IsSuccessStatusCode)
            {
                string err = json?["error_description"]?.GetValue<string>() ?? json?["error"]?.GetValue<string>() ?? resp.StatusCode.ToString();
                if (err.Contains("redirect", StringComparison.OrdinalIgnoreCase))
                    err = T("w portalu Discord dodaj adres {0} w OAuth2 → Redirects", RedirectUri);
                Status = T("Discord odrzucił logowanie: {0}", err);
                if (form["grant_type"] == "refresh_token") { _cfg.DiscordRefreshToken = ""; _cfg.DiscordAccessToken = ""; _cfg.Save(); }
                return null;
            }
            string access = json?["access_token"]?.GetValue<string>() ?? "";
            _cfg.DiscordAccessToken = Protect(access);
            _cfg.DiscordRefreshToken = Protect(json?["refresh_token"]?.GetValue<string>() ?? "");
            _cfg.DiscordTokenExpires = DateTime.UtcNow.AddSeconds(json?["expires_in"]?.GetValue<int>() ?? 3600);
            _cfg.Save();
            return access;
        }
        catch (Exception ex)
        {
            Status = T("Błąd Discorda: {0}", ex.Message);
            return null;
        }
    }

    // ---------- kanał głosowy ----------

    async Task SelectChannelAsync(JsonObject? channel)
    {
        string old = _channelId;
        if (old != "")
            foreach (var evt in ChannelEvents)
                try { await Command("UNSUBSCRIBE", new JsonObject { ["channel_id"] = old }, evt); } catch { }
        ResetChannel();
        if (channel == null || channel["id"] == null) { Changed?.Invoke(); return; }

        string id = channel["id"]!.GetValue<string>();
        string guild = channel["guild_id"]?.GetValue<string>() ?? "";
        string name = channel["name"]?.GetValue<string>() ?? "";
        string guildName = "";
        if (guild != "")
            try { guildName = (await Command("GET_GUILD", new JsonObject { ["guild_id"] = guild }))?["data"]?["name"]?.GetValue<string>() ?? ""; } catch { }
        else if (name == "") name = T("rozmowa prywatna");

        lock (_lock)
        {
            _channelId = id;
            _channelName = name;
            _guildName = guildName;
            if (channel["voice_states"] is JsonArray states)
                foreach (var s in states) Upsert(s);
        }
        foreach (var evt in ChannelEvents)
            await Command("SUBSCRIBE", new JsonObject { ["channel_id"] = id }, evt);
        Status = T("Połączono z Discordem — kanał: {0}", name);
        Changed?.Invoke();
    }

    static readonly string[] ChannelEvents = ["VOICE_STATE_CREATE", "VOICE_STATE_UPDATE", "VOICE_STATE_DELETE", "SPEAKING_START", "SPEAKING_STOP"];

    void ResetChannel()
    {
        lock (_lock)
        {
            _channelId = _channelName = _guildName = "";
            _members.Clear();
        }
    }

    /// <summary>Dodaje / aktualizuje osobę z obiektu voice state (wywoływać pod _lock).</summary>
    Member? Upsert(JsonNode? s)
    {
        var user = s?["user"];
        string id = user?["id"]?.GetValue<string>() ?? "";
        if (id == "") return null;
        if (!_members.TryGetValue(id, out var m)) _members[id] = m = new Member { Id = id };
        m.Name = Str(s?["nick"]) ?? Str(user?["global_name"]) ?? Str(user?["username"]) ?? id;
        var vs = s?["voice_state"];
        m.Muted = Bool(vs?["mute"]) || Bool(vs?["self_mute"]) || Bool(s?["mute"]);
        m.Deaf = Bool(vs?["deaf"]) || Bool(vs?["self_deaf"]);
        return m;
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() != "" ? s : null;
    static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    void OnEvent(string evt, JsonNode? data)
    {
        switch (evt)
        {
            case "VOICE_CHANNEL_SELECT":
                string? ch = Str(data?["channel_id"]);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        JsonObject? info = null;
                        if (ch != null) info = (await Command("GET_CHANNEL", new JsonObject { ["channel_id"] = ch }))?["data"] as JsonObject;
                        await SelectChannelAsync(info);
                        if (ch == null) Status = T("Połączono z Discordem.");
                    }
                    catch (Exception ex) { Status = T("Błąd Discorda: {0}", ex.Message); }
                });
                return;
            case "VOICE_STATE_CREATE":
            {
                Member? m;
                lock (_lock) m = Upsert(data);
                if (m != null && m.Id != _myId && _cfg.DiscordVoiceJoinNotices && !_cfg.IsIgnored(UidPrefix + m.Id))
                    Notice?.Invoke(new Notice("Discord · " + T("{0} dołączył(a) do kanału", m.Name), NoticeKind.Join, ToClient(m), T("{0} wchodzi", m.Name)));
                break;
            }
            case "VOICE_STATE_UPDATE":
                lock (_lock) Upsert(data);
                break;
            case "VOICE_STATE_DELETE":
            {
                Member? m = null;
                string id = data?["user"]?["id"]?.GetValue<string>() ?? "";
                lock (_lock) if (_members.Remove(id, out var removed)) m = removed;
                if (m != null && m.Id != _myId && _cfg.DiscordVoiceJoinNotices && !_cfg.IsIgnored(UidPrefix + m.Id))
                    Notice?.Invoke(new Notice("Discord · " + T("{0} rozłączył(a) się", m.Name), NoticeKind.Leave, ToClient(m)));
                break;
            }
            case "SPEAKING_START":
            case "SPEAKING_STOP":
            {
                string id = Str(data?["user_id"]) ?? "";
                lock (_lock)
                {
                    if (!_members.TryGetValue(id, out var m)) return;
                    m.Talking = evt == "SPEAKING_START";
                }
                break;
            }
            case "NOTIFICATION_CREATE":
            {
                if (!_cfg.DiscordMessagesEnabled) return;
                string title = Str(data?["title"]) ?? "Discord";
                string body = Str(data?["body"]) ?? Str(data?["message"]?["content"]) ?? "";
                var author = data?["message"]?["author"];
                ClientInfo? who = null;
                if (Str(author?["id"]) is { } aid)
                {
                    if (_cfg.IsIgnored(UidPrefix + aid)) return;
                    who = new ClientInfo { Id = IdOf(aid), Uid = UidPrefix + aid, Nickname = Str(author?["global_name"]) ?? Str(author?["username"]) ?? title };
                }
                if (body.Length > 300) body = body[..300] + "…";
                Notice?.Invoke(new Notice("💬 Discord · " + title + (body != "" ? ": " + body : ""), NoticeKind.Message, who,
                    T("Wiadomość z Discorda od {0}", who?.Nickname ?? title)));
                return;
            }
            default:
                return;
        }
        Changed?.Invoke();
    }

    // ---------- testy (--design-check) ----------

    /// <summary>Ustawia kanał tak, jakby przyszedł z GET_SELECTED_VOICE_CHANNEL (bez połączenia z Discordem).</summary>
    public void TestSetChannel(string myId, JsonObject channel, string guildName)
    {
        lock (_lock)
        {
            _myId = myId;
            _channelId = channel["id"]!.GetValue<string>();
            _channelName = channel["name"]?.GetValue<string>() ?? "";
            _guildName = guildName;
            _members.Clear();
            if (channel["voice_states"] is JsonArray states) foreach (var st in states) Upsert(st);
        }
    }

    public void TestEvent(string evt, JsonNode? data) => OnEvent(evt, data);

    // ---------- protokół IPC ----------

    bool Open()
    {
        for (int i = 0; i < 10; i++)
        {
            try
            {
                var p = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                p.Connect(300);
                _pipe = p;
                Write(0, new JsonObject { ["v"] = 1, ["client_id"] = _cfg.DiscordAppId.Trim() }).Wait();
                return true;
            }
            catch (TimeoutException) { }
            catch (Exception) { ClosePipe(); }
        }
        return false;
    }

    bool _ready;

    void ReadLoop(CancellationToken ct)
    {
        var pipe = _pipe;
        if (pipe == null) return;
        try
        {
            var header = new byte[8];
            while (!ct.IsCancellationRequested)
            {
                if (!ReadExact(pipe, header)) break;
                int op = BitConverter.ToInt32(header, 0), len = BitConverter.ToInt32(header, 4);
                if (len < 0 || len > 4 << 20) break;
                var body = new byte[len];
                if (!ReadExact(pipe, body)) break;
                if (op == 2) { Status = T("Discord zamknął połączenie: {0}", Encoding.UTF8.GetString(body)); break; }   // CLOSE
                if (op == 3) { _ = Write(4, JsonNode.Parse(body)!); continue; }                                           // PING → PONG
                var msg = JsonNode.Parse(body);
                string? nonce = Str(msg?["nonce"]);
                string evt = Str(msg?["evt"]) ?? "";
                if (evt == "READY") { _ready = true; continue; }
                if (nonce != null && _waiting.TryRemove(nonce, out var tcs)) { tcs.TrySetResult(msg!); continue; }
                if (Str(msg?["cmd"]) == "DISPATCH" && evt != "") OnEvent(evt, msg?["data"]);
            }
        }
        catch { }
        finally
        {
            _ready = false;
            foreach (var w in _waiting) w.Value.TrySetException(new IOException(T("Discord zamknął połączenie.")));
            _waiting.Clear();
        }
    }

    static bool ReadExact(Stream s, byte[] buf)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = s.Read(buf, read, buf.Length - read);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    async Task Write(int op, JsonNode payload)
    {
        var pipe = _pipe ?? throw new IOException(T("Brak połączenia z Discordem."));
        var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var frame = new byte[8 + body.Length];
        BitConverter.GetBytes(op).CopyTo(frame, 0);
        BitConverter.GetBytes(body.Length).CopyTo(frame, 4);
        body.CopyTo(frame, 8);
        await _write.WaitAsync();
        try { await pipe.WriteAsync(frame); await pipe.FlushAsync(); }
        finally { _write.Release(); }
    }

    /// <summary>Wysyła polecenie RPC i czeka na odpowiedź z tym samym nonce. Błąd Discorda = IOException.</summary>
    async Task<JsonNode?> Command(string cmd, JsonObject args, string? evt = null, TimeSpan? timeout = null)
    {
        // Pierwsza ramka po połączeniu to READY — poczekaj na nią chwilę.
        for (int i = 0; i < 50 && !_ready && _pipe != null; i++) await Task.Delay(100);
        string nonce = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[nonce] = tcs;
        var msg = new JsonObject { ["cmd"] = cmd, ["args"] = args, ["nonce"] = nonce };
        if (evt != null) msg["evt"] = evt;
        await Write(1, msg);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(10)));
        _waiting.TryRemove(nonce, out _);
        if (done != tcs.Task) throw new TimeoutException(T("Discord nie odpowiada."));
        var r = await tcs.Task;
        if (Str(r["evt"]) == "ERROR")
            throw new IOException(Str(r["data"]?["message"]) ?? "error");
        return r;
    }

    void ClosePipe()
    {
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _ready = false;
    }

    // ---------- szyfrowanie sekretów w config.json (DPAPI, tylko to konto Windows) ----------

    public static string Protect(string plain)
    {
        if (plain == "") return "";
        try { return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser)); }
        catch { return plain; }
    }

    public static string Unprotect(string stored)
    {
        if (!stored.StartsWith("dpapi:")) return stored;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[6..]), null, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        ClosePipe();
    }
}
