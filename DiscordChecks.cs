using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;

namespace TS6Overlay;

/// <summary>Kontrole integracji z Discordem bez połączenia z Discordem (część --design-check).</summary>
public static class DiscordChecks
{
    public static void Run(string output)
    {
        CheckWebhook();
        CheckSecrets();
        CheckVoice(output);
        CheckPresence();
        File.WriteAllText(Path.Combine(output, "discord-checks.txt"), "PASS");
    }

    static void Fail(string message) => throw new InvalidOperationException(message);

    static void CheckWebhook()
    {
        foreach (var ok in new[] { "https://discord.com/api/webhooks/123/abc-DEF_9", "https://ptb.discord.com/api/webhooks/1/x", "https://discordapp.com/api/webhooks/1/x" })
            if (!DiscordWebhook.IsValidUrl(ok)) Fail("Valid webhook URL rejected: " + ok);
        foreach (var bad in new[] { "", "http://discord.com/api/webhooks/1/x", "https://evil.com/api/webhooks/1/x", "https://discord.com.evil.com/api/webhooks/1/x", "https://discord.com/api/webhooks/1/x?wait=1" })
            if (DiscordWebhook.IsValidUrl(bad)) Fail("Invalid webhook URL accepted: " + bad);

        var cfg = new Config { DiscordWebhookJoins = true, DiscordWebhookFriends = false };
        var who = new ClientInfo { Id = 1, Uid = "ts-uid", Nickname = "*Ola_" };
        var join = DiscordWebhook.Line(cfg, new Notice("→ *Ola_ dołączył(a) do kanału", NoticeKind.Join, who), "Pluton 9");
        if (join == null || !join.Contains(@"\*Ola\_") || !join.Contains("**Pluton 9**") || join.Contains("→"))
            Fail("Webhook join line is not escaped or formatted: " + join);
        if (DiscordWebhook.Line(cfg, new Notice("★ Ola", NoticeKind.Friend, who), "") != null) Fail("Disabled friend notices must not be sent.");
        if (DiscordWebhook.Line(cfg, new Notice("Kamil: hej", NoticeKind.Message, who), "") != null) Fail("Messages must never be sent to a webhook.");
        var fromDiscord = new ClientInfo { Uid = DiscordVoice.UidPrefix + "5", Nickname = "Kuba" };
        if (DiscordWebhook.Line(cfg, new Notice("Discord · Kuba dołączył(a) do kanału", NoticeKind.Join, fromDiscord), "") != null)
            Fail("Discord events must not be echoed back to Discord.");
        var payload = JsonNode.Parse(DiscordWebhook.Payload("@everyone hi"))!;
        if (payload["allowed_mentions"]?["parse"] is not JsonArray { Count: 0 }) Fail("Webhook payload must disable mentions.");
    }

    static void CheckSecrets()
    {
        const string secret = "very-secret-value";
        var stored = DiscordVoice.Protect(secret);
        if (stored.Contains(secret) || !stored.StartsWith("dpapi:")) Fail("Client secret is not encrypted.");
        if (DiscordVoice.Unprotect(stored) != secret) Fail("Encrypted secret does not round-trip.");
        if (DiscordVoice.Unprotect("dpapi:broken") != "") Fail("Broken secret must read as empty.");
        if (DiscordVoice.Protect("") != "") Fail("Empty secret must stay empty.");
    }

    static void CheckVoice(string output)
    {
        var cfg = new Config { DiscordVoiceEnabled = true, DiscordVoiceJoinNotices = true, DiscordMessagesEnabled = true, DiscordAppId = "1" };
        cfg.IgnoredClients.Add(new Ignored { Uid = DiscordVoice.UidPrefix + "99" });
        var voice = new DiscordVoice(cfg);
        var notices = new List<Notice>();
        voice.Notice += notices.Add;
        if (voice.View() != null) Fail("No channel must mean no Discord section.");

        JsonObject State(string id, string name, bool selfMute = false) => new()
        {
            ["nick"] = name,
            ["user"] = new JsonObject { ["id"] = id, ["username"] = name.ToLowerInvariant() },
            ["voice_state"] = new JsonObject { ["self_mute"] = selfMute, ["self_deaf"] = false },
        };
        voice.TestSetChannel("10", new JsonObject
        {
            ["id"] = "500", ["name"] = "Ogólny",
            ["voice_states"] = new JsonArray(State("10", "Ja", selfMute: true), State("20", "Kuba"), State("99", "Bot")),
        }, "Klan");
        var view = voice.View() ?? throw new InvalidOperationException("Discord section missing.");
        if (view.ConnectionId != DiscordVoice.ConnectionId || view.Channel != "Ogólny" || view.Server != "Discord · Klan")
            Fail("Discord section header is wrong.");
        if (view.Members.Count != 2 || !view.MyInputMuted) Fail("Discord members, ignore list or own mute state are wrong.");

        voice.TestEvent("SPEAKING_START", new JsonObject { ["user_id"] = "20", ["channel_id"] = "500" });
        if (voice.View()!.Members.Single(m => m.Nickname == "Kuba").Talking != true) Fail("Speaking start not applied.");
        voice.TestEvent("SPEAKING_STOP", new JsonObject { ["user_id"] = "20" });
        if (voice.View()!.Members.Single(m => m.Nickname == "Kuba").Talking) Fail("Speaking stop not applied.");

        voice.TestEvent("VOICE_STATE_CREATE", State("30", "Ola"));
        if (voice.View()!.Members.Count != 3 || notices.LastOrDefault()?.Kind != NoticeKind.Join || !notices[^1].Text.StartsWith("Discord · "))
            Fail("Discord join not applied or not announced.");
        voice.TestEvent("VOICE_STATE_UPDATE", State("30", "Ola", selfMute: true));
        if (!voice.View()!.Members.Single(m => m.Nickname == "Ola").InputMuted) Fail("Discord mute update not applied.");
        voice.TestEvent("VOICE_STATE_DELETE", State("30", "Ola"));
        if (voice.View()!.Members.Count != 2 || notices[^1].Kind != NoticeKind.Leave) Fail("Discord leave not applied or not announced.");
        int before = notices.Count;
        voice.TestEvent("VOICE_STATE_CREATE", State("99", "Bot"));
        if (notices.Count != before) Fail("Ignored Discord user must not be announced.");

        voice.TestEvent("NOTIFICATION_CREATE", new JsonObject
        {
            ["title"] = "Kuba", ["body"] = "idziemy?",
            ["message"] = new JsonObject { ["content"] = "idziemy?", ["author"] = new JsonObject { ["id"] = "20", ["username"] = "kuba" } },
        });
        if (notices[^1].Kind != NoticeKind.Message || !notices[^1].Text.Contains("Kuba: idziemy?")) Fail("Discord message not shown.");

        // Nakładka: sekcja Discorda pod TS ma własny nagłówek i zwiększa wysokość.
        var ocfg = new Config { ShowChannelList = true };
        var ts = OverlayView.DemoState(ocfg);
        double Height(OverlayState s)
        {
            var v = new OverlayView(ocfg, preview: true);
            v.ApplyTheme(Theme.ByName("Aurora"));
            v.Render(s);
            v.Measure(new Size(600, 2000)); v.Arrange(new Rect(v.DesiredSize)); v.UpdateLayout();
            return v.ActualHeight;
        }
        var both = new OverlayState(new List<ServerView>(ts.Servers) { voice.View()! });
        if (Height(both) <= Height(ts)) Fail("Discord section is not rendered.");
        var alone = new OverlayState(new List<ServerView> { voice.View()! });
        if (Height(alone) <= 0) Fail("Discord section alone is not rendered.");

        cfg.DiscordVoiceEnabled = false;
        if (voice.View() != null) Fail("Disabled voice channel must hide the Discord section.");
    }

    static void CheckPresence()
    {
        var cfg = new Config
        {
            DiscordEnabled = true, DiscordAppId = "1", DiscordShowMicState = true,
            DiscordButtonLabel = "Dołącz na TS — bardzo długa etykieta przycisku", DiscordButtonUrl = "https://tmspk.gg/abc", DiscordButtonDownload = true,
        };
        using var presence = new DiscordPresence(cfg);
        var state = OverlayView.DemoState(cfg, muted: true);
        presence.Update(state);
        var pending = typeof(DiscordPresence).GetField("_pending", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(presence) as string
            ?? throw new InvalidOperationException("Presence activity was not prepared.");
        var activity = JsonNode.Parse(pending)!;
        if (activity["buttons"] is not JsonArray { Count: 2 } buttons) { Fail("Presence buttons missing."); return; }
        if (buttons[0]!["label"]!.GetValue<string>().Length > 32 || buttons[0]!["url"]!.GetValue<string>() != "https://tmspk.gg/abc")
            Fail("Presence button label or URL is wrong.");
        if (!(activity["assets"]?["large_image"]?.GetValue<string>() ?? "").StartsWith("https://"))
            Fail("Presence must fall back to the app icon.");
        if (activity["assets"]?["small_image"] == null) Fail("Presence mic state icon missing.");

        cfg.DiscordButtonUrl = "ts3server://example";
        cfg.DiscordButtonDownload = false;
        presence.Update(state);
        pending = (string)typeof(DiscordPresence).GetField("_pending", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(presence)!;
        if (JsonNode.Parse(pending)!["buttons"] != null) Fail("Non-https button must be dropped.");
    }
}
