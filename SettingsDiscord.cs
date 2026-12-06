using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using static TS6Overlay.L;

namespace TS6Overlay;

public partial class SettingsWindow
{
    TextBlock _discordVoiceStatus = null!, _webhookStatus = null!;

    static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    UIElement DiscordTab()
    {
        var p = Page();

        // ---------- aplikacja (wspólna dla statusu i kanału głosowego) ----------
        p.Children.Add(Header("Aplikacja Discord"));
        p.Children.Add(Hint("Status, kanał głosowy i wiadomości korzystają z Twojej własnej aplikacji w portalu Discord (darmowa, jednorazowo ok. 2 minut). Wymagają uruchomionej aplikacji Discord na tym komputerze."));
        var appId = Input(220);
        appId.Text = _cfg.DiscordAppId;
        p.Children.Add(Row(Label("Application ID", 120), appId, Btn("Zastosuj", () =>
        {
            var id = appId.Text.Trim();
            if (id != "" && !id.All(char.IsDigit)) { Info(T("Application ID to sam ciąg cyfr, np. 1234567890123456789.")); return; }
            _cfg.DiscordAppId = id;
            Changed();
        }), Btn("Otwórz portal Discord", () => OpenUrl("https://discord.com/developers/applications"))));
        p.Children.Add(Hint("1. Otwórz portal Discord i zaloguj się.\n" +
                            "2. Kliknij „New Application” i nadaj nazwę, np. „TeamSpeak” — Discord pokaże ją jako „Gra w TeamSpeak”.\n" +
                            "3. Skopiuj „Application ID” z zakładki „General Information”, wklej powyżej i kliknij „Zastosuj”."));

        // ---------- status (Rich Presence) ----------
        p.Children.Add(Header("Status w Discordzie"));
        p.Children.Add(Hint("Twój profil Discord pokaże np. „Na TeamSpeaku: Pluton 6 · 3 osób na kanale” z licznikiem czasu."));
        p.Children.Add(Check("Pokazuj status w Discordzie", () => _cfg.DiscordEnabled, v => _cfg.DiscordEnabled = v));
        p.Children.Add(Check("Pokazuj nazwę kanału", () => _cfg.DiscordShowChannel, v => _cfg.DiscordShowChannel = v));
        p.Children.Add(Check("Pokazuj nazwę serwera", () => _cfg.DiscordShowServer, v => _cfg.DiscordShowServer = v));
        p.Children.Add(Check("Pokazuj ikonę stanu mikrofonu (włączony / wyciszony)", () => _cfg.DiscordShowMicState, v => _cfg.DiscordShowMicState = v));
        var img = Input(260);
        img.Text = _cfg.DiscordLargeImage;
        p.Children.Add(Row(Label("Obrazek (opcjonalnie)", 160), img, Btn("Zastosuj", () => { _cfg.DiscordLargeImage = img.Text.Trim(); Changed(); })));
        p.Children.Add(Hint("Nazwa obrazka dodanego w portalu (Rich Presence → Art Assets) albo adres https do obrazka. Puste = ikona TS6 Overlay."));
        var btnLabel = Input(160);
        btnLabel.Text = _cfg.DiscordButtonLabel;
        var btnUrl = Input(260);
        btnUrl.Text = _cfg.DiscordButtonUrl;
        p.Children.Add(Row(Label("Przycisk w statusie", 160), btnLabel, btnUrl, Btn("Zastosuj", () =>
        {
            var url = btnUrl.Text.Trim();
            if (url != "" && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)))
            { Info(T("Adres przycisku musi zaczynać się od https:// (Discord nie przyjmuje linków ts3server://).")); return; }
            _cfg.DiscordButtonLabel = btnLabel.Text.Trim();
            _cfg.DiscordButtonUrl = url;
            Changed();
        })));
        p.Children.Add(Hint("Np. „Dołącz na TS” z zaproszeniem https://tmspk.gg/… (TeamSpeak: prawy przycisk na serwerze → Zaproś znajomego). Puste = bez przycisku. " +
                            "Uwaga: Discord nie pokazuje przycisków Tobie — widzą je tylko inni."));
        p.Children.Add(Check("Drugi przycisk: „Pobierz TS6 Overlay”", () => _cfg.DiscordButtonDownload, v => _cfg.DiscordButtonDownload = v));
        _discordStatus = Hint("");
        p.Children.Add(_discordStatus);

        // ---------- kanał głosowy i wiadomości (RPC) ----------
        p.Children.Add(Header("Kanał głosowy i wiadomości z Discorda"));
        p.Children.Add(Hint("Nakładka pokaże osoby z Twojego kanału głosowego na Discordzie (kto mówi, kto ma wyciszony mikrofon) jako osobną sekcję pod TeamSpeakiem — działa też bez TeamSpeaka."));
        p.Children.Add(Check("Pokazuj kanał głosowy Discorda w nakładce", () => _cfg.DiscordVoiceEnabled, v => _cfg.DiscordVoiceEnabled = v));
        p.Children.Add(Check("Powiadamiaj, gdy ktoś wchodzi / wychodzi z kanału na Discordzie", () => _cfg.DiscordVoiceJoinNotices, v => _cfg.DiscordVoiceJoinNotices = v));
        p.Children.Add(Check("Pokazuj wiadomości z Discorda w nakładce", () => _cfg.DiscordMessagesEnabled, v => _cfg.DiscordMessagesEnabled = v));
        p.Children.Add(Hint("Wiadomości: te same, o których Discord powiadamia na pulpicie (prywatne, wzmianki, kanały z włączonymi powiadomieniami). Discord nie wysyła ich, gdy jego okno jest aktywne."));

        var secret = new PasswordBox
        {
            Width = 260, Background = InputBg, Foreground = Fg, BorderBrush = Line, CaretBrush = Fg,
            Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (_cfg.DiscordClientSecret != "") secret.Password = "••••••••";
        p.Children.Add(Row(Label("Client Secret", 120), secret, Btn("Zastosuj", () =>
        {
            var s = secret.Password.Trim();
            if (s == "••••••••") return;
            _cfg.DiscordClientSecret = DiscordVoice.Protect(s);
            secret.Password = s == "" ? "" : "••••••••";
            Changed();
        })));
        p.Children.Add(Row(
            Btn("Połącz z Discordem", () =>
            {
                if (_cfg.DiscordAppId == "" || _cfg.DiscordClientSecret == "") { Info(T("Najpierw podaj Application ID i Client Secret.")); return; }
                if (!_cfg.DiscordVoiceEnabled && !_cfg.DiscordMessagesEnabled) { _cfg.DiscordVoiceEnabled = true; _cfg.Save(); }
                _app.DiscordVc.Authorize();
            }, primary: true),
            Btn("Odłącz konto", () => { _app.DiscordVc.Forget(); })));
        p.Children.Add(Hint("Jednorazowa konfiguracja (w tej samej aplikacji co wyżej):\n" +
                            "1. W portalu otwórz OAuth2, kliknij „Reset Secret” i skopiuj Client Secret do pola powyżej.\n" +
                            "2. W OAuth2 → Redirects dodaj adres http://localhost i zapisz zmiany.\n" +
                            "3. Kliknij „Połącz z Discordem” i zatwierdź dostęp w oknie, które pokaże Discord.\n" +
                            "Discord udostępnia te dane tylko właścicielowi aplikacji i osobom dodanym w App Testers — znajomi zakładają własną aplikację albo dodaj ich jako testerów. " +
                            "Sekret i dostęp są zapisane zaszyfrowane, tylko dla Twojego konta Windows."));
        _discordVoiceStatus = Hint("");
        p.Children.Add(_discordVoiceStatus);

        // ---------- webhook ----------
        p.Children.Add(Header("Powiadomienia na kanał Discorda (webhook)"));
        p.Children.Add(Hint("Program wysyła na wybrany kanał tekstowy Twojego serwera Discord wiadomości typu „Kamil dołączył(a) do kanału” i podsumowanie wieczoru na TS. Działa bez portalu deweloperskiego."));
        p.Children.Add(Check("Wysyłaj powiadomienia na Discorda", () => _cfg.DiscordWebhookEnabled, v => _cfg.DiscordWebhookEnabled = v));
        var hook = Input(380);
        hook.Text = _cfg.DiscordWebhookUrl;
        p.Children.Add(Row(Label("Adres webhooka", 120), hook, Btn("Zastosuj", () =>
        {
            var url = hook.Text.Trim();
            if (url != "" && !DiscordWebhook.IsValidUrl(url)) { Info(T("To nie jest adres webhooka Discorda (https://discord.com/api/webhooks/…).")); return; }
            _cfg.DiscordWebhookUrl = url;
            Changed();
        }), Btn("Wyślij test", async () =>
        {
            var url = hook.Text.Trim();
            if (DiscordWebhook.IsValidUrl(url) && url != _cfg.DiscordWebhookUrl) { _cfg.DiscordWebhookUrl = url; Changed(); }
            _webhookStatus.Text = T("Wysyłam…");
            _webhookStatus.Text = await _app.Webhook.TestAsync();
        })));
        p.Children.Add(Hint("Jak zdobyć adres: na Discordzie Ustawienia serwera → Integracje → Webhooki → Nowy webhook → wybierz kanał → „Kopiuj adres URL webhooka”. " +
                            "Kto zna ten adres, może pisać na ten kanał — nie udostępniaj go."));
        p.Children.Add(Check("Wejścia i wyjścia z Twojego kanału na TS", () => _cfg.DiscordWebhookJoins, v => _cfg.DiscordWebhookJoins = v));
        p.Children.Add(Check("Znajomi (ulubieni) online na serwerze", () => _cfg.DiscordWebhookFriends, v => _cfg.DiscordWebhookFriends = v));
        p.Children.Add(Check("Podsumowanie sesji po wyjściu z TS (kto był, kto najwięcej mówił)", () => _cfg.DiscordWebhookSummary, v => _cfg.DiscordWebhookSummary = v));
        _webhookStatus = Hint("");
        p.Children.Add(_webhookStatus);
        return Scroll(p);
    }

    void DiscordTimerTick()
    {
        if (_discordVoiceStatus != null)
            _discordVoiceStatus.Text = !_cfg.DiscordVoiceEnabled && !_cfg.DiscordMessagesEnabled ? T("Wyłączone.") : _app.DiscordVc.Status;
        if (_webhookStatus != null && _app.Webhook.Status != "" && _webhookStatus.Text != T("Wysyłam…"))
            _webhookStatus.Text = _app.Webhook.Status;
    }
}
