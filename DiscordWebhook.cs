using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static TS6Overlay.L;

namespace TS6Overlay;

/// <summary>
/// Wysyła zdarzenia z TeamSpeaka na kanał tekstowy Discorda przez webhook (Ustawienia serwera → Integracje → Webhooki).
/// Zdarzenia z kilku sekund łączymy w jedną wiadomość; wzmianki (@everyone, @nick) są wyłączone.
/// </summary>
public sealed class DiscordWebhook
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly Regex Valid = new(@"^https://(?:(?:canary|ptb)\.)?discord(?:app)?\.com/api/webhooks/\d+/[\w-]+$", RegexOptions.IgnoreCase);

    readonly Config _cfg;
    readonly List<string> _queue = new();
    readonly object _lock = new();
    bool _sending;
    DateTime _sessionStart;
    Dictionary<string, (string Nick, TimeSpan Talk)> _talkAtStart = new();
    readonly HashSet<string> _seen = new();

    public string Status { get; private set; } = "";

    public DiscordWebhook(Config cfg) => _cfg = cfg;

    public static bool IsValidUrl(string url) => Valid.IsMatch(url.Trim());

    bool Enabled => _cfg.DiscordWebhookEnabled && IsValidUrl(_cfg.DiscordWebhookUrl);

    /// <summary>Zdarzenie z TS (wątek UI). Zdarzenia z Discorda pomijamy — nie ma sensu odsyłać ich na Discorda.</summary>
    public void OnNotice(Notice n, string channel)
    {
        if (!Enabled) return;
        if (n.Who != null && !IsDiscord(n)) _seen.Add(n.Who.Nickname);
        if (Line(_cfg, n, channel) is { } line) Enqueue(line);
    }

    static bool IsDiscord(Notice n) => n.Who?.Uid.StartsWith(DiscordVoice.UidPrefix) == true || n.Text.Contains("Discord · ");

    /// <summary>Treść wiadomości dla zdarzenia albo null, gdy tego zdarzenia nie wysyłamy.</summary>
    public static string? Line(Config cfg, Notice n, string channel)
    {
        if (IsDiscord(n)) return null;
        bool send = n.Kind switch
        {
            NoticeKind.Join or NoticeKind.Leave => cfg.DiscordWebhookJoins,
            NoticeKind.Friend => cfg.DiscordWebhookFriends,
            _ => false,
        };
        if (!send) return null;
        string icon = n.Kind switch { NoticeKind.Join => "🟢", NoticeKind.Leave => "🔴", _ => "⭐" };
        string where = channel != "" && n.Kind != NoticeKind.Friend ? $" · **{Escape(channel)}**" : "";
        return $"{icon} {Escape(n.Text.TrimStart('→', '←', ' '))}{where}";
    }

    /// <summary>Połączenie z serwerem TS zaczęło się / skończyło (wątek UI) — do podsumowania sesji.</summary>
    public void OnSession(bool connected, Stats stats, IEnumerable<ClientInfo> present)
    {
        if (connected)
        {
            _sessionStart = DateTime.Now;
            _talkAtStart = stats.People.ToDictionary(p => p.Key, p => (p.Value.Nickname, p.Value.TotalTalk));
            _seen.Clear();
            foreach (var c in present) _seen.Add(c.Nickname);
            return;
        }
        if (!Enabled || !_cfg.DiscordWebhookSummary || _sessionStart == default) return;
        var length = DateTime.Now - _sessionStart;
        _sessionStart = default;
        if (length < TimeSpan.FromMinutes(5)) return;   // krótkie wejścia nie zasługują na podsumowanie

        var talk = stats.People
            .Select(p => (p.Value.Nickname, Talk: p.Value.TotalTalk - (_talkAtStart.TryGetValue(p.Key, out var s) ? s.Talk : TimeSpan.Zero)))
            .Where(p => p.Talk >= TimeSpan.FromSeconds(30))
            .OrderByDescending(p => p.Talk).Take(5).ToList();
        var sb = new StringBuilder();
        sb.Append("📋 **").Append(T("Podsumowanie sesji na TeamSpeaku")).Append("** · ").Append(Duration(length));
        if (_seen.Count > 0) sb.Append('\n').Append(T("Byli: {0}", Escape(string.Join(", ", _seen.Order(StringComparer.CurrentCultureIgnoreCase)))));
        if (talk.Count > 0)
        {
            sb.Append('\n').Append(T("Najwięcej mówili:"));
            int i = 1;
            foreach (var (nick, t) in talk) sb.Append($"\n{i++}. {Escape(nick)} — {Duration(t)}");
        }
        Enqueue(sb.ToString(), immediate: true);
    }

    static string Duration(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : $"{t.Seconds} s";

    /// <summary>Znaki formatowania Markdown Discorda w nickach i nazwach kanałów.</summary>
    public static string Escape(string s) => Regex.Replace(s, @"([\\*_~`|>#\[\]()])", @"\$1");

    /// <summary>Przycisk „Wyślij test” w ustawieniach.</summary>
    public async Task<string> TestAsync()
    {
        if (!IsValidUrl(_cfg.DiscordWebhookUrl)) return T("To nie jest adres webhooka Discorda.");
        var err = await PostAsync("✅ " + T("TS6 Overlay jest połączony z tym kanałem."));
        return Status = err ?? T("Wysłano — sprawdź kanał na Discordzie.");
    }

    void Enqueue(string line, bool immediate = false)
    {
        lock (_lock)
        {
            _queue.Add(line);
            if (_sending) return;
            _sending = true;
        }
        _ = Task.Run(async () =>
        {
            if (!immediate) await Task.Delay(TimeSpan.FromSeconds(4));   // zbierz zdarzenia z kilku sekund
            while (true)
            {
                string text;
                lock (_lock)
                {
                    if (_queue.Count == 0) { _sending = false; return; }
                    var take = new List<string>();
                    int len = 0;
                    while (_queue.Count > 0 && len + _queue[0].Length + 1 <= 1900) { len += _queue[0].Length + 1; take.Add(_queue[0]); _queue.RemoveAt(0); }
                    if (take.Count == 0) { take.Add(_queue[0][..1900]); _queue.RemoveAt(0); }
                    text = string.Join("\n", take);
                }
                var err = await PostAsync(text);
                Status = err ?? T("Ostatnia wiadomość wysłana o {0}.", DateTime.Now.ToString("HH:mm"));
            }
        });
    }

    /// <summary>Treść żądania: bez wzmianek (@everyone, @nick, role) — nick z TS nie może nikogo pingować.</summary>
    public static string Payload(string content) => new JsonObject
    {
        ["username"] = "TS6 Overlay",
        ["content"] = content,
        ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
    }.ToJsonString();

    /// <summary>null = wysłano; inaczej opis błędu. Przy limicie (429) czeka i ponawia raz.</summary>
    async Task<string?> PostAsync(string content)
    {
        var payload = Payload(content);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var resp = await Http.PostAsync(_cfg.DiscordWebhookUrl.Trim(), new StringContent(payload, Encoding.UTF8, "application/json"));
                if (resp.IsSuccessStatusCode) return null;
                if ((int)resp.StatusCode == 429 && attempt == 0)
                {
                    double wait = 2;
                    try { wait = JsonNode.Parse(await resp.Content.ReadAsStringAsync())?["retry_after"]?.GetValue<double>() ?? 2; } catch { }
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0.5, 30)));
                    continue;
                }
                return (int)resp.StatusCode == 404 ? T("Webhook nie istnieje — mógł zostać usunięty na Discordzie.") : T("Discord odrzucił wiadomość ({0}).", (int)resp.StatusCode);
            }
            catch (Exception ex) { return T("Błąd Discorda: {0}", ex.Message); }
        }
        return T("Discord odrzucił wiadomość ({0}).", 429);
    }
}
