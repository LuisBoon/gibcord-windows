using System.Net.Http.Json;
using GibCord.Core;

namespace GibCord.Core.Tests;

/// <summary>6.9.1 na żywo: umowa z serwerem (super reakcje, styl nicku, dźwięki wejścia, profil na serwerze, ustawienia) — tylko kopia testowa z DC_TEST_HOOKS=1.</summary>
public sealed class Live691Tests(LivePair p) : IClassFixture<LivePair>
{
    /// <summary>Starsza kopia serwera (bez flag 6.9.1) — nie ma czego sprawdzać.</summary>
    async Task<bool> Old() { await p.Until(() => p.A.Info is not null && p.B.Info is not null, "/api/info"); return !p.A.Feature("superReactions"); }
    static Server Common(GibCordClient c) => c.Store.ServerOfChannel(c.Store.Servers.SelectMany(s => s.Channels).First(x => x.Name == "pogaduchy").Id)!;

    [LiveFact]
    public async Task SuperReakcje()
    {
        if (await Old()) return;
        var (a, b) = (p.A, p.B);
        var chan = a.Store.Servers.SelectMany(s => s.Channels).First(c => c.Name == "pogaduchy").Id;
        await a.OpenChannel(chan); await b.OpenChannel(chan);
        var text = $"wygrana {Guid.NewGuid():N}";
        Assert.Null(await a.Send(chan, text));
        Message? mb = null;
        await p.Until(() => (mb = b.Store.Window(chan).Items.Find(m => m.Content == text)) is not null, "wiadomość u B");
        var bursts = new List<ReactionBurst>();
        a.Store.Burst += bursts.Add;
        Assert.Null(await b.ToggleReaction(mb!, "🔥"));
        await p.Until(() => a.Store.Window(chan).Items.Find(m => m.Content == text)?.Reactions.Count == 1, "zwykła reakcja u A");
        Assert.Empty(bursts);
        await p.Until(() => b.Store.Window(chan).Items.Find(m => m.Content == text)!.Reactions.Count == 1, "zwykła reakcja u B");
        Assert.Null(await b.SuperReaction(b.Store.Window(chan).Items.Find(m => m.Content == text)!, "🔥")); // podniesienie
        await p.Until(() => bursts.Count == 1, "wybuch u A");
        var r = a.Store.Window(chan).Items.Find(m => m.Content == text)!.Reactions.Single();
        Assert.Equal([b.Store.Me.Id], r.SuperIds!);
        Assert.Equal((chan, "🔥", b.Store.Me.Id), (bursts[0].Key, bursts[0].Emoji, bursts[0].UserId));
        await p.Until(() => b.Store.Window(chan).Items.Find(m => m.Content == text)!.Reactions.Single().IsSuper, "super u B");
        Assert.Null(await b.SuperReaction(b.Store.Window(chan).Items.Find(m => m.Content == text)!, "🔥")); // druga = zdjęcie
        await p.Until(() => a.Store.Window(chan).Items.Find(m => m.Content == text)!.Reactions.Count == 0, "zdjęta");
        a.Store.Burst -= bursts.Add;
    }

    [LiveFact]
    public async Task StylNickuIUstawienia()
    {
        if (await Old()) return;
        var (a, b) = (p.A, p.B);
        var srv = Common(a).Id;
        var bid = b.Store.Me.Id;
        await b.Api.PatchMe(new Dictionary<string, object?> { ["nameStyle"] = new NameStyle("fredoka", ["#FFB98F", "#e8708f"], "polysk").ToPatch() });
        await p.Until(() => a.Store.NameStyleOf(bid, a.Store.ServerById(srv)) is { Font: "fredoka", Fx: "polysk" }, "styl u A");
        // na serwerze „zwykły nick” mimo stylu ogólnego
        var m = await b.Api.PatchServerProfile(srv, ServerLook.Diff(new Member(), new Member { NameStyle = new NameStyle() }));
        Assert.True(m.NameStyle!.IsPlain);
        await p.Until(() => a.Store.NameStyleOf(bid, a.Store.ServerById(srv)) is null, "zwykły nick na serwerze");
        Assert.NotNull(a.Store.NameStyleOf(bid, null));
        await b.Api.PatchServerProfile(srv, new() { ["nameStyle"] = null });
        await p.Until(() => a.Store.NameStyleOf(bid, a.Store.ServerById(srv)) is not null, "znów jak w ogólnym");
        // właściciel wyłącza style
        await a.Api.PatchJson($"servers/{srv}", new Dictionary<string, object?> { ["nameStyles"] = false, ["entranceSounds"] = false });
        await p.Until(() => b.Store.ServerById(srv) is { NameStyles: false, EntranceSounds: false }, "wyłączone style i dźwięki");
        Assert.Null(b.Store.NameStyleOf(bid, b.Store.ServerById(srv)));
        await a.Api.PatchJson($"servers/{srv}", new Dictionary<string, object?> { ["nameStyles"] = true, ["entranceSounds"] = true });
        await p.Until(() => b.Store.ServerById(srv) is { NameStyles: true, EntranceSounds: true }, "włączone z powrotem");
        await b.Api.PatchMe(new Dictionary<string, object?> { ["nameStyle"] = null });
        await p.Until(() => a.Store.U(bid)!.NameStyle is null, "styl zdjęty");
        // ustawienia: motyw z nowszej wersji zostaje nietknięty przy zmianie ikony
        await b.PatchSettings(Themes.ToSettings("custom", new CustomTheme("#0f766e", "#dfe7d8")));
        await p.Until(() => Themes.FromSettings(b.Store.Me.Settings) is { Theme: "custom", Base: "light" }, "własny jasny motyw z konta");
        await b.PatchSettings(new() { ["theme"] = "glass", ["themeX"] = new { id = "kosmos2027", @base = "glass" } });
        await Task.WhenAll(b.PatchSettings(new() { ["appIcon"] = "zlota" }), b.PatchSettings(new() { ["entranceMute"] = true }));
        var (me, _) = await b.Api.GetMe();
        Assert.Equal(("glass", "kosmos2027", "zlota", true), (me.Settings.Str("theme"), me.Settings.Prop("themeX").Str("id"), me.Settings.Str("appIcon"), me.Settings.Bool("entranceMute")));
        Assert.Equal("glass", Themes.FromSettings(me.Settings)!.Value.Theme);
        await b.PatchSettings(Themes.ToSettings("forest"));
        (me, _) = await b.Api.GetMe();
        Assert.Equal(("forest", System.Text.Json.JsonValueKind.Null), (me.Settings.Str("theme"), me.Settings.Prop("themeX").ValueKind));
        await b.PatchSettings(new() { ["entranceMute"] = false });
    }

    [LiveFact]
    public async Task ProfilNaSerwerzeIModerator()
    {
        if (await Old()) return;
        var (a, b) = (p.A, p.B);
        var srv = Common(a).Id;
        var bid = b.Store.Me.Id;
        var now = new Member { Bio = "tu jestem kapitanem", Pronouns = "ona/jej", BannerColor = "#4fd1c5", Decor = ServerLook.None, ProfileFx = "konfetti", ProfileTheme = ["#112233", "#445566"] };
        b.Store.PutMember(srv, await b.Api.PatchServerProfile(srv, ServerLook.Diff(new Member(), now)));
        await p.Until(() => a.Store.ProfileOf(bid, a.Store.ServerById(srv))?.Bio == "tu jestem kapitanem", "profil u A");
        var seen = a.Store.ProfileOf(bid, a.Store.ServerById(srv))!;
        Assert.Equal(("ona/jej", "#4fd1c5", null, null, "konfetti"), (seen.Pronouns, seen.Banner, seen.BannerImage, seen.Decor, seen.ProfileFx));
        Assert.NotEqual("tu jestem kapitanem", a.Store.ProfileOf(bid, null)!.Bio); // poza serwerem ogólny
        // obrazek banera: banner = adres, kolor zostaje
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var up = (await b.Api.PostImage($"servers/{srv}/members/@me/banner", new MemoryStream(png), "image/png")).To<Member>()!;
        Assert.StartsWith("/uploads/", up.Banner);
        Assert.Equal("#4fd1c5", up.BannerColor);
        await p.Until(() => a.Store.ProfileOf(bid, a.Store.ServerById(srv))?.BannerImage == up.Banner, "baner u A");
        // moderator czyści opis, zaimki i baner; ramka, efekt i kolory zostają
        var cleared = await a.Api.ClearMemberProfile(srv, bid);
        Assert.Equal((null, null, null, null), (cleared.Bio, cleared.Pronouns, cleared.Banner, cleared.BannerColor));
        Assert.Equal((ServerLook.None, "konfetti"), (cleared.Decor, cleared.ProfileFx));
        var log = await a.Api.GetJson($"servers/{srv}/audit?limit=5");
        Assert.Contains(log.Prop("entries").EnumerateArray(), e => e.Str("action") == "member_profile_clear");
        var left = await b.Api.PatchServerProfile(srv, new() { ["decor"] = null, ["profileFx"] = null, ["profileTheme"] = null });
        Assert.False(ServerLook.HasOwn(left));
    }

    [LiveFact]
    public async Task DzwiekiWejscia()
    {
        if (await Old()) return;
        var (a, b) = (p.A, p.B);
        var srv = Common(a);
        var voice = srv.Channels.FirstOrDefault(c => c.IsVoice && !c.IsStage)?.Id ?? (await a.Api.PostJson($"servers/{srv.Id}/channels", new { name = "Rozmowa", type = "voice" })).Long("id")!.Value;
        await p.Until(() => b.Store.ChannelById(voice) is not null, "kanał głosowy u B");
        b.SetEntrance(await b.Api.SetEntrance("default", "tada", null));
        await b.Api.SetEntrance("dm", null, null);
        var e = await b.Api.GetEntrance();
        Assert.Equal(("🎉 Tadam", false), e.Label("default", b.SoundOf));
        Assert.Equal(("cisza", true), e.Label("dm", b.SoundOf));
        Assert.Equal("/sounds/tada.mp3", e.UrlFor(srv.Id.ToString()));
        await p.Until(() => b.Entrance?.Of("dm")?.Kind == "off", "entrance_update na własnym urządzeniu");
        var mp3 = new byte[403]; "ID3"u8.CopyTo(mp3);
        var up = await b.Api.UploadEntrance(srv.Id.ToString(), new MemoryStream(mp3), "audio/mpeg", "Moje fanfary", 2.4);
        Assert.Equal(("🎵 Moje fanfary", false), up.Label(srv.Id.ToString(), b.SoundOf));
        // wejście do rozmowy: A słyszy dźwięk B (pierwsza minuta po starcie serwera jest cicha — przesuwamy zegar testowy)
        using (var http = new HttpClient { DefaultRequestHeaders = { { "X-DC-Client", "app" } } }) (await http.PostAsJsonAsync(new Uri(LivePair.Url, "/api/_test/clock"), new { offsetMs = 120_000 })).EnsureSuccessStatusCode();
        var heard = new List<EntrancePlay>();
        a.EntrancePlayed += heard.Add;
        await a.JoinVoice(voice);
        await p.Until(() => a.Store.Voice.GetValueOrDefault(voice)?.Any(m => m.UserId == a.Store.Me.Id) == true, "A w rozmowie");
        await b.JoinVoice(voice);
        await p.Until(() => heard.Count == 1, "dźwięk wejścia B u A");
        Assert.Equal((voice, b.Store.Me.Id, "🎵 Moje fanfary", 3000), (heard[0].ChannelId, heard[0].UserId, heard[0].Label, heard[0].MaxMs));
        Assert.StartsWith("/uploads/", heard[0].Url);
        a.EntrancePlayed -= heard.Add;
        await b.LeaveVoice(); await a.LeaveVoice();
        Assert.Null((await b.Api.DeleteEntrance(srv.Id.ToString())).Of(srv.Id.ToString()));
        await b.Api.DeleteEntrance("dm");
        Assert.Empty((await b.Api.DeleteEntrance("default")).Items);
    }
}
