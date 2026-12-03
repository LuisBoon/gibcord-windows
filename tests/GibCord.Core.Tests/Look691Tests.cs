using System.Net;
using System.Text;
using System.Text.Json;
using GibCord.Core;

namespace GibCord.Core.Tests;

/// <summary>6.9.1 część 2 (wygląd): super reakcje, styl nicku, dźwięk wejścia, motywy i ikony, profil na serwerze — wszystko, co da się sprawdzić bez okien.</summary>
public class Look691Tests
{
    static GatewayEvent Ev(string json) { var d = JsonDocument.Parse(json).RootElement.Clone(); return new(d.Str("t")!, d); }

    static Store Make(string serverExtra = "", string meExtra = "")
    {
        var st = Json.Deserialize<StateResponse>($$"""
        {"me":{"id":1,"username":"jan","displayName":"Jan","color":"#ffb98f"{{meExtra}} },
         "users":{"2":{"id":2,"username":"ola","displayName":"Ola","color":"#9fe3d5","bio":"ogólny opis","banner":"#112233","bannerImage":"/uploads/a/ogolny.png","decor":"korona","profileFx":"snieg",
                       "nameStyle":{"font":"fredoka","colors":["#ffb98f","#e8708f"],"fx":"polysk"} },
                  "3":{"id":3,"username":"kuba","displayName":"Kuba","nameStyle":null} },
         "servers":[{"id":100,"name":"Ekipa","ownerId":2,"roles":[{"id":7,"name":"Mod","color":"#ff0000","position":2}],
                     "channels":[{"id":10,"serverId":100,"name":"ogólny"},{"id":11,"serverId":100,"name":"Pogaduchy","type":"voice"}],
                     "members":[{"userId":1,"roleIds":[7]},{"userId":2,"roleIds":[7]},{"userId":3}]{{serverExtra}} }],
         "dms":[{"id":20,"userIds":[1,2]}]}
        """)!;
        var s = new Store();
        s.Load(st);
        return s;
    }

    // ───────────── 1A super reakcje ─────────────

    [Fact]
    public void SuperReakcjaZRamkiIWybuchTylkoRaz()
    {
        var s = Make();
        s.SetWindow(10, [new Message { Id = 5, ChannelId = 10, AuthorId = 2, Content = "wygraliśmy", CreatedAt = 1 }], hasOlder: false);
        var bursts = new List<ReactionBurst>();
        var order = new List<string>();
        s.Changed += c => { if (c.Kind == ChangeKind.MessageUpdated) order.Add("wiadomość"); };
        s.Burst += b => { bursts.Add(b); order.Add("wybuch"); };
        const string frame = """{"t":"reaction_update","messageId":5,"channelId":10,"reactions":[{"emoji":"🔥","userIds":[2,3],"superIds":[3]},{"emoji":"👍","userIds":[2]}],"burst":{"emoji":"🔥","userId":3}}""";
        s.Apply(Ev(frame));
        var m = s.Window(10).Items[0];
        Assert.True(m.Reactions[0].IsSuper);
        Assert.Equal([3L], m.Reactions[0].SuperIds!);
        Assert.False(m.Reactions[1].IsSuper);
        Assert.Null(m.Reactions[1].SuperIds);
        Assert.Equal(new ReactionBurst(10, 5, "🔥", 3), Assert.Single(bursts));
        Assert.Equal(["wiadomość", "wybuch"], order); // najpierw nowy chip, potem wybuch z niego
        s.Apply(Ev(frame)); // odtworzenie po wczytaniu stanu
        Assert.Single(bursts);
        // zwykła reakcja i ramka ze starego serwera: bez wybuchu
        s.Apply(Ev("""{"t":"reaction_update","messageId":5,"channelId":10,"reactions":[{"emoji":"🔥","userIds":[2]}]}"""));
        Assert.Single(bursts);
        Assert.False(s.Window(10).Items[0].Reactions[0].IsSuper);
    }

    [Fact]
    public void WybuchNieDlaZablokowanychAniNieotwartychKanalow()
    {
        var s = Make();
        var n = 0;
        s.Burst += _ => n++;
        s.Apply(Ev("""{"t":"reaction_update","messageId":5,"channelId":10,"reactions":[],"burst":{"emoji":"🔥","userId":3}}""")); // okna wiadomości nie ma
        s.SetWindow(10, [new Message { Id = 5, ChannelId = 10, AuthorId = 2, CreatedAt = 1 }], hasOlder: false);
        s.Apply(Ev("""{"t":"block_update","blocked":[3]}"""));
        s.Apply(Ev("""{"t":"reaction_update","messageId":5,"channelId":10,"reactions":[],"burst":{"emoji":"🔥","userId":3}}"""));
        Assert.Equal(0, n);
    }

    sealed class Http(Func<HttpRequestMessage, string, string> reply) : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, string Body)> Calls = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            var body = q.Content is null ? "" : await q.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((q.Method.Method, q.RequestUri!.PathAndQuery, body));
            return new(HttpStatusCode.OK) { Content = new StringContent(reply(q, body), Encoding.UTF8, "application/json") };
        }
    }

    const string Info691 = """{"version":"6.9.1","features":{"superReactions":true,"nameStyles":true,"entranceSounds":true,"serverProfiles":true}}""";

    static (GibCordClient C, Http H) Client(string info, Func<HttpRequestMessage, string, string>? reply = null)
    {
        var h = new Http((q, b) => q.RequestUri!.AbsolutePath.EndsWith("/info") ? info : reply?.Invoke(q, b) ?? "{}");
        var c = new GibCordClient(new Uri("http://127.0.0.1:1/"), new MemoryTokenStore("t"), null, a => a(), h);
        typeof(GibCordClient).GetProperty("Info")!.SetValue(c, Json.Deserialize<Info>(info));
        return (c, h);
    }

    [Fact]
    public async Task SuperReakcjaDodajeIZdejmuje()
    {
        var (c, h) = Client(Info691);
        c.Store.Load(new StateResponse { Me = new User { Id = 1 } });
        var m = new Message { Id = 5, ChannelId = 10, Reactions = [new Reaction { Emoji = "🔥", UserIds = [1] }] };
        Assert.Null(await c.SuperReaction(m, "🔥")); // moja zwykła → podniesiona, nie zdjęta
        m.Reactions[0].SuperIds = [1];
        Assert.Null(await c.SuperReaction(m, "🔥")); // druga super = zdjęcie
        Assert.Equal("PUT", h.Calls[0].Method);
        Assert.EndsWith("/messages/5/reactions/%F0%9F%94%A5?super=1", h.Calls[0].Path);
        Assert.Equal("DELETE", h.Calls[1].Method);
        Assert.DoesNotContain("super", h.Calls[1].Path);
    }

    [Fact]
    public async Task SerwerBezFlagDostajeZwyklaReakcje()
    {
        var (c, h) = Client("""{"version":"6.8.4","features":{"profile2":true}}""");
        c.Store.Load(new StateResponse { Me = new User { Id = 1 } });
        foreach (var f in new[] { "superReactions", "nameStyles", "entranceSounds", "serverProfiles" }) Assert.False(c.Feature(f));
        await c.SuperReaction(new Message { Id = 5 }, "🔥");
        Assert.DoesNotContain("super", h.Calls.Single().Path);
    }

    // ───────────── 2C styl nicku ─────────────

    [Fact]
    public void StylNickuZKontaISerwera()
    {
        var s = Make();
        var srv = s.ServerById(100)!;
        Assert.True(srv.NameStyles); // serwer bez pola (6.8) = włączone
        Assert.Equal("fredoka", s.NameStyleOf(2, srv)!.Font);
        Assert.Equal(["#ffb98f", "#e8708f"], s.NameStyleOf(2, null)!.Colors!);
        Assert.Null(s.NameStyleOf(3, srv));
        s.Apply(Ev("""{"t":"member_update","serverId":100,"member":{"userId":2,"roleIds":[7],"nameStyle":{"font":"pixel","colors":null,"fx":"none"}}}"""));
        Assert.Equal("pixel", s.NameStyleOf(2, srv)!.Font);
        Assert.Equal("fredoka", s.NameStyleOf(2, null)!.Font); // w rozmowie prywatnej ogólny
        // same wartości domyślne na serwerze = tutaj zwykły nick, mimo stylu ogólnego
        s.Apply(Ev("""{"t":"member_update","serverId":100,"member":{"userId":2,"roleIds":[7],"nameStyle":{"font":"default","colors":null,"fx":"none"}}}"""));
        Assert.Null(s.NameStyleOf(2, srv));
    }

    [Fact]
    public void SerwerMozeWylaczycStyle()
    {
        var s = Make(""","nameStyles":false,"entranceSounds":false""");
        var srv = s.ServerById(100)!;
        Assert.False(srv.NameStyles);
        Assert.False(srv.EntranceSounds);
        Assert.Null(s.NameStyleOf(2, srv));
        Assert.Equal("#ff0000", s.NameColor(2, srv)); // kolor roli jak dotąd
        Assert.NotNull(s.NameStyleOf(2, null));
    }

    [Theory]
    [InlineData("""{"font":"comic","colors":["#ffffff"],"fx":"dym"}""", "default", 1, "none")] // nieznane z nowszej wersji → domyślne
    [InlineData("""{"font":"hand","colors":["czerwony"],"fx":"neon"}""", "hand", 0, "neon")]
    [InlineData("""{"font":"hand","colors":["#AABBCC","#112233","#445566"]}""", "hand", 0, "none")]
    [InlineData("""{"colors":["#AABBCC"]}""", "default", 1, "none")]
    [InlineData("""{"font":5,"colors":"#ffffff","fx":null}""", "default", 0, "none")]
    public void ZlyStylNieWywracaStanu(string json, string font, int colors, string fx)
    {
        var u = Json.Deserialize<User>($$"""{"id":2,"username":"ola","nameStyle":{{json}} }""")!;
        Assert.Equal(font, u.NameStyle!.Font);
        Assert.Equal(colors, u.NameStyle.Colors?.Count ?? 0);
        Assert.Equal(fx, u.NameStyle.Fx);
        if (colors > 0) Assert.All(u.NameStyle.Colors!, c => Assert.Equal(c.ToLowerInvariant(), c));
    }

    [Theory]
    [InlineData("\"neon\"")]
    [InlineData("7")]
    [InlineData("null")]
    [InlineData("[1,2]")]
    public void StylInnegoKsztaltuToBrakStylu(string json) => Assert.Null(Json.Deserialize<User>($$"""{"id":2,"nameStyle":{{json}} }""")!.NameStyle);

    [Fact]
    public void StylDoZapisuITamIZPowrotem()
    {
        var st = new NameStyle("fredoka", ["#ffb98f"], "polysk");
        Assert.Equal("""{"font":"fredoka","colors":["#ffb98f"],"fx":"polysk"}""", JsonSerializer.Serialize(st.ToPatch(), Json.Options));
        Assert.Equal("""{"font":"default","colors":null,"fx":"none"}""", JsonSerializer.Serialize(new NameStyle().ToPatch(), Json.Options));
        var back = Json.Deserialize<User>(Json.Serialize(new User { Id = 1, NameStyle = st }))!.NameStyle;
        Assert.True(st.SameAs(back));
        Assert.False(st.SameAs(st with { Fx = "neon" }));
        Assert.True(NameStyle.Same(null, null));
        Assert.False(NameStyle.Same(st, null));
    }

    public static IEnumerable<object[]> AllThemes() => Themes.All.Select(t => new object[] { t.Id });

    static void Min(double min, string hex, IReadOnlyList<Rgb> on, string what) => Assert.True(Rgb.Hex(hex).Worst(on) >= min - .01, $"{what}: {hex} ma kontrast {Rgb.Hex(hex).Worst(on):0.00}");

    [Theory]
    [MemberData(nameof(AllThemes))]
    public void KoloryNickuCzytelneWKazdymMotywie(string theme)
    {
        var surf = Themes.Of(theme).Surf;
        foreach (var fx in NameStyle.Effects)
            foreach (var cols in new[] { null, new[] { "#000000" }, ["#ffffff"], ["#1b1531", "#f5f2f9"], ["#808080", "#ff0000"], ["#0000ff", "#ffff00"] })
            {
                var p = NamePaint.Of(new NameStyle("pixel", cols, fx.Id), "#ffb98f", surf);
                if (cols is null && fx.Id == "none") { Assert.Null(p); continue; } // sama czcionka: kolor jak dotąd
                foreach (var (at, hex) in p!.Stops) { Min(4.5, hex, surf, $"{theme}/{fx.Id}"); Assert.InRange(at, 0, 1); }
                Assert.Equal(fx.Id is "polysk" or "tecza" ? fx.Id : "none", p.Anim);
                Assert.Equal(fx.Id == "neon", p.Glow is not null);
            }
        Assert.Null(NamePaint.Of(null, "#ffb98f", surf));
        Assert.Null(NamePaint.Of(new NameStyle(), "#ffb98f", surf));
    }

    [Fact]
    public void PoswiataNeonuNaJasnymTleZostajeWWybranymKolorze()
    {
        var p = NamePaint.Of(new NameStyle("pixel", ["#9ee05a", "#7cc7ff"], "neon"), "#ffb98f", Themes.Of("light").Surf)!;
        Assert.Equal("#7cc7ff", p.Glow);
        Assert.NotEqual("#7cc7ff", p.Stops[^1].Hex); // same litery są przyciemnione, żeby były czytelne
    }

    [Fact]
    public void KolorCzytelnyZostajeBezZmian()
    {
        var p = NamePaint.Of(new NameStyle("default", ["#ffb98f", "#9ee05a"]), null, Themes.Of("glass").Surf)!;
        Assert.Equal(["#ffb98f", "#9ee05a"], p.Stops.Select(x => x.Hex)); // dopasowanie tylko przy rysowaniu i tylko, gdy trzeba
    }

    // ───────────── 3B dźwięk wejścia ─────────────

    const string EntranceJson = """
        {"t":"entrance_update","items":[{"scope":"default","kind":"builtin","builtin":"tada","name":"tada","url":"/sounds/tada.mp3"},{"scope":"dm","kind":"off","name":"","url":null},
         {"scope":"100","kind":"sound","soundId":9,"serverId":100,"name":"Bęben","url":"/uploads/b/beben.mp3"},{"scope":"101","kind":"sound","soundId":8,"name":"Orzeł","url":null,"missing":true},
         {"scope":"102","kind":"upload","name":"Fanfary","url":"/uploads/c/f.mp3"}],"max":{"seconds":3,"bytes":1048576}}
        """;

    [Fact]
    public void ListaDzwiekowWejscia()
    {
        var e = JsonDocument.Parse(EntranceJson).RootElement.To<EntranceInfo>()!;
        Sound? Snd(long id) => id == 9 ? new Sound { Id = 9, Emoji = "🥁", Name = "Bęben" } : null;
        Assert.Equal(("🎉 Tadam", false), e.Label("default", Snd)); // nazwa wbudowanego po polsku
        Assert.Equal(("cisza", true), e.Label("dm", Snd));
        Assert.Equal(("🥁 Bęben", false), e.Label("100", Snd));
        Assert.Equal(("dźwięk usunięty", true), e.Label("101", Snd));
        Assert.Equal(("🎵 Fanfary", false), e.Label("102", Snd));
        Assert.Equal(("jak domyślny", true), e.Label("103", Snd));
        Assert.Equal("/sounds/tada.mp3", e.UrlFor("103")); // wyjątku nie ma → domyślny
        Assert.Null(e.UrlFor("dm"));                        // cisza to cisza, nie domyślny
        Assert.Null(e.UrlFor("101"));                       // skasowany dźwięk: nic, domyślny też nie
        Assert.Equal(("brak", true), new EntranceInfo().Label("default", Snd));
        Assert.Equal(("brak", true), new EntranceInfo().Label("100", Snd));
        Assert.Null(new EntranceInfo().UrlFor("100"));
        Assert.Equal(1048576, e.Max.Bytes);
    }

    [Fact]
    public void KiedyGraDzwiekWejscia()
    {
        (bool, bool) D(long ch = 11, long mine = 11, long who = 2, string? url = "/sounds/tada.mp3", bool mute = false, bool um = false, bool bl = false, bool deaf = false) =>
            EntranceRules.Decide(ch, mine, who, 1, url, mute, um, bl, deaf);
        Assert.Equal((true, true), D());
        Assert.Equal((false, false), D(mine: 0));
        Assert.Equal((false, false), D(mine: 12));       // inna rozmowa
        Assert.Equal((false, false), D(mute: true));     // wyciszone cudze
        Assert.Equal((true, true), D(who: 1, mute: true)); // własny słyszę
        Assert.Equal((false, false), D(um: true));
        Assert.Equal((false, false), D(bl: true));
        Assert.Equal((true, false), D(deaf: true));      // wygłuszony: podpis bez dźwięku
        Assert.Equal((false, false), D(url: "https://obcy.example/x.mp3"));
        Assert.Equal((false, false), D(url: null));
    }

    [Fact]
    public void UciecieNaTrzechSekundachZeSciszeniem()
    {
        Assert.Equal(3000, EntranceRules.Clamp(null));
        Assert.Equal(3000, EntranceRules.Clamp(60000));
        Assert.Equal(500, EntranceRules.Clamp(10));
        Assert.Equal(1, EntranceRules.Gain(0, 3000));
        Assert.Equal(1, EntranceRules.Gain(2750, 3000));
        Assert.Equal(.5, EntranceRules.Gain(2875, 3000), 3);
        Assert.Equal(0, EntranceRules.Gain(3000, 3000));
        Assert.Equal(0, EntranceRules.Gain(9000, 3000));
    }

    [Fact]
    public async Task RamkaEntrancePlayWMojejRozmowie()
    {
        var c = new GibCordClient(new Uri("https://przyklad.test"), new MemoryTokenStore("t"), null, a => a()) { Offline = true };
        c.Store.Load(new StateResponse { Me = new User { Id = 1 }, Users = new() { [2] = new User { Id = 2, Username = "ola" } } });
        var played = new List<EntrancePlay>();
        c.EntrancePlayed += played.Add;
        void Send(string json) { var ev = Ev(json); c.Store.Apply(ev); typeof(GibCordClient).GetMethod("OnVoiceEvent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(c, [ev]); }
        const string frame = """{"t":"entrance_play","channelId":11,"userId":2,"url":"/sounds/tada.mp3","name":"tada","volume":0.5,"maxMs":3000}""";
        Send(frame);
        Assert.Empty(played); // nie jestem w rozmowie
        await c.JoinVoice(11);
        Send(frame);
        Assert.Equal(new EntrancePlay(11, 2, "/sounds/tada.mp3", .5, 3000, "🎉 Tadam"), Assert.Single(played));
        Assert.Equal("🎉 Tadam", c.SoundLabels[2].Label);
        Send("""{"t":"user_update","user":{"id":1,"username":"jan","settings":{"entranceMute":true}}}""");
        Assert.True(c.EntranceMuted);
        Send(frame);
        Assert.Single(played);
        Send(EntranceJson);
        Assert.Equal(5, c.Entrance!.Items.Count);
    }

    [Fact]
    public async Task ZapisDzwiekuWejscia()
    {
        var (c, h) = Client(Info691, (_, _) => """{"items":[],"max":{"seconds":3,"bytes":1048576}}""");
        await c.Api.SetEntrance("default", "tada", null);
        await c.Api.SetEntrance("100", null, 9);
        await c.Api.SetEntrance("dm", null, null);
        await c.Api.DeleteEntrance("100");
        await c.Api.UploadEntrance("default", new MemoryStream([1, 2, 3]), "audio/mpeg", "Moje fanfary", 2.456);
        Assert.Equal(("PUT", "/api/v1/me/entrance/default", """{"builtin":"tada"}"""), h.Calls[0]);
        Assert.Equal(("PUT", "/api/v1/me/entrance/100", """{"soundId":9}"""), h.Calls[1]);
        Assert.Equal(("PUT", "/api/v1/me/entrance/dm", """{"off":true}"""), h.Calls[2]);
        Assert.Equal("DELETE", h.Calls[3].Method);
        Assert.Equal("/api/v1/me/entrance/default/upload?name=Moje%20fanfary&duration=2.46", h.Calls[4].Path);
    }

    [Fact]
    public void SprawdzenieWlasnegoPliku()
    {
        var max = new EntranceMax();
        Assert.Null(EntranceRules.CheckFile("fanfary.mp3", 50_000, 2.9, max));
        Assert.Null(EntranceRules.CheckFile("fanfary.MP3", 50_000, 3.04, max)); // dopełnienie ramki MP3
        Assert.Contains("najwyżej 3 s", EntranceRules.CheckFile("fanfary.wav", 50_000, 4.2, max));
        Assert.Contains("najwyżej", EntranceRules.CheckFile("fanfary.ogg", 2_000_000, 2, max));
        Assert.NotNull(EntranceRules.CheckFile("film.mp4", 50_000, 2, max));
        Assert.NotNull(EntranceRules.CheckFile("pusty.mp3", 10, 0, max));
        Assert.Equal("moje fanfary", EntranceRules.NameOf(@"moje_fanfary.mp3"));
        Assert.Equal("Własny dźwięk", EntranceRules.NameOf("_.mp3"));
        Assert.InRange(EntranceRules.NameOf(new string('a', 31) + "🎉🎉.mp3").Length, 1, 32);
    }

    static byte[] Ogg(string head, long granule)
    {
        static byte[] Page(byte[] body, long gr, byte flags)
        {
            var b = new byte[28 + body.Length];
            "OggS"u8.CopyTo(b); b[5] = flags;
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(6), gr);
            b[26] = 1; b[27] = (byte)body.Length; body.CopyTo(b, 28);
            return b;
        }
        var first = new byte[30];
        if (head == "vorbis") { first[0] = 1; "vorbis"u8.CopyTo(first.AsSpan(1)); first[11] = 2; System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(first.AsSpan(12), 44100); }
        else { "OpusHead"u8.CopyTo(first); first[8] = 1; first[9] = 2; System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(first.AsSpan(10), 312); System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(first.AsSpan(12), 48000); }
        return [.. Page(first, 0, 2), .. Page(new byte[40], -1, 0), .. Page(new byte[40], granule, 4)];
    }

    [Fact]
    public void DlugoscOggBezDekodowania()
    {
        Assert.Equal(2.5, OggInfo.Seconds(Ogg("vorbis", 110250)), 3);
        Assert.Equal(2, OggInfo.Seconds(Ogg("opus", 96312)), 3); // Opus: 48 kHz minus pominięty początek
        Assert.Equal(0, OggInfo.Seconds([1, 2, 3]));
        Assert.Equal(0, OggInfo.Seconds(new byte[500]));
        Assert.Equal(0, OggInfo.Seconds("OggS"u8.ToArray()));
    }

    // ───────────── 5C motywy i ikony ─────────────

    [Fact]
    public void DwadziesciaMotywowISzescIkon()
    {
        Assert.Equal(20, Themes.All.Length);
        Assert.Equal(20, Themes.All.Select(t => t.Id).Distinct().Count());
        Assert.Equal(["glass", "light", "midnight", "forest", "cherry"], Themes.All.Take(5).Select(t => t.Id));
        Assert.Equal(6, Themes.Icons.Length);
        Assert.Equal(["light", "lod", "brzoskwinia"], Themes.All.Where(t => Themes.Of(t.Id).Light).Select(t => t.Id));
    }

    [Fact]
    public void DotychczasoweMotywyBezZmian()
    {
        var g = Themes.Of("glass");
        Assert.Equal(("#1b1531", "#1d6b74", "#6b2d7c", "#c6653f", "#ffb98f", "#e8708f", "#2a1630", "#2a2147", "#181230", "#f6f2fb", .62, .42, "#241c3b"),
            (g.Base, g.B1, g.B2, g.B3, g.Accent, g.G2, g.OnAccent, g.Surface, g.Page, g.Ink, g.Mu, g.Mu2, g.Ring));
        var f = Themes.Of("forest");
        Assert.Equal(("#b5e48c", "#d9ed92", "#76c893", "#1d2c23", "#0e1813", "#1a281f"), (f.Accent, f.G1, f.G2, f.Surface, f.Page, f.Ring));
        Assert.True(Themes.Of("midnight").Flat);
        Assert.Equal("#2c1322", Themes.Of("cherry").Surface);
    }

    static void CheckReadable(Palette p, string what)
    {
        Rgb ink = Rgb.Hex(p.Ink);
        Min(4.5, p.Ink, p.Surf, what + " tekst");
        foreach (var s in p.Surf)
            foreach (var (a, n) in new[] { (p.Mu, "szary"), (p.Mu2, "słaby") })
                Assert.True(Rgb.Contrast(s.Mix(ink, a), s) >= 4.49, $"{what} {n} na {s}: {Rgb.Contrast(s.Mix(ink, a), s):0.00}");
        foreach (var (hex, n) in new[] { (p.Accent, "akcent"), (p.Green, "zielony"), (p.Red, "czerwony"), (p.Yellow, "żółty"), (p.Teal, "morski"), (p.Link, "link"), (p.Code, "kod"), (p.Mention, "wzmianka") }) Min(4.5, hex, p.Surf, what + " " + n);
        Min(4.5, p.OnAccent, [Rgb.Hex(p.Accent), Rgb.Hex(p.G1), Rgb.Hex(p.G2)], what + " napis na akcencie");
        foreach (var (hex, n) in new[] { (p.Green, "zielony"), (p.Yellow, "żółty"), (p.Teal, "morski") }) Min(4.5, p.OnAccent, [Rgb.Hex(hex)], what + " napis na " + n);
        foreach (var h in new[] { p.Base, p.B1, p.B2, p.B3, p.Surface, p.Page, p.Ring, p.Accent }) Assert.Matches("^#[0-9a-f]{6}$", h);
    }

    [Theory]
    [MemberData(nameof(AllThemes))]
    public void NoweMotywyCzytelne(string id)
    {
        if (id is "glass" or "midnight" or "forest" or "cherry") return; // te zostają takie, jakie były
        CheckReadable(Themes.Of(id), id);
    }

    [Fact]
    public void WlasnyMotywZawszeCzytelny()
    {
        var rnd = new Random(691);
        string H() => $"#{rnd.Next(256):x2}{rnd.Next(256):x2}{rnd.Next(256):x2}";
        var pairs = new List<(string Bg, string Ac)> { ("#808080", "#808080"), ("#000000", "#000000"), ("#ffffff", "#ffffff"), ("#ff0000", "#00ff00"), ("#ffff00", "#ffffff"), ("#0000ff", "#0000ff"), ("#777777", "#ff00ff") };
        for (var i = 0; i < 300; i++) pairs.Add((H(), H()));
        foreach (var (bg, ac) in pairs) CheckReadable(Themes.Of("custom", new CustomTheme(ac, bg)), $"tło {bg} akcent {ac}");
    }

    // ── themeX: w settings.theme zawsze wartość znana starym aplikacjom, nowy motyw obok (umowa 5C, zmiana 3.12) ──

    static LookChoice Read(string json) => Themes.FromSettings(JsonDocument.Parse(json).RootElement)!.Value;

    [Theory]
    [InlineData("ocean", "glass", "{\"theme\":\"glass\",\"themeX\":{\"id\":\"ocean\",\"base\":\"glass\"}}")]             // nowy ciemny
    [InlineData("lod", "light", "{\"theme\":\"light\",\"themeX\":{\"id\":\"lod\",\"base\":\"light\"}}")]                 // nowy jasny
    [InlineData("brzoskwinia", "light", "{\"theme\":\"light\",\"themeX\":{\"id\":\"brzoskwinia\",\"base\":\"light\"}}")]
    [InlineData("glass", "glass", "{\"theme\":\"glass\",\"themeX\":null}")]                                                  // powrót do starych
    [InlineData("light", "light", "{\"theme\":\"light\",\"themeX\":null}")]
    [InlineData("forest", "forest", "{\"theme\":\"forest\",\"themeX\":null}")]
    public void ZapisIOdczytMotywu(string id, string theme, string json)
    {
        Assert.Equal(json, JsonSerializer.Serialize(Themes.ToSettings(id), Json.Options));
        var c = Read(json);
        Assert.Equal((id, theme, true), (c.Theme, c.Base, c.ThemeKnown));
    }

    [Theory]
    [InlineData("#7cc7ff", "#10213a", "glass")] // własny ciemny
    [InlineData("#0f766e", "#dfe7d8", "light")] // własny jasny
    public void WlasnyMotywZapisujeBaze(string ac, string bg, string b)
    {
        var json = JsonSerializer.Serialize(Themes.ToSettings("custom", new CustomTheme(ac, bg)), Json.Options);
        Assert.Equal($$$"""{"theme":"{{{b}}}","themeX":{"id":"custom","base":"{{{b}}}"},"customTheme":{"ac":"{{{ac}}}","bg":"{{{bg}}}"}}""", json);
        var c = Read(json);
        Assert.Equal(("custom", b, new CustomTheme(ac, bg)), (c.Theme, c.Base, c.Custom));
        Assert.Equal(b == "light", Themes.Of(c.Theme, c.Custom).Light);
    }

    [Fact]
    public void DoThemeNigdyNieTrafiaNoweId()
    {
        foreach (var id in Themes.All.Select(t => t.Id).Append("custom").Append("kosmos2027"))
        {
            var d = Themes.ToSettings(id);
            Assert.True(d.ContainsKey("themeX")); // oba pola zawsze razem
            Assert.Contains((string)d["theme"]!, new[] { "glass", "light", "midnight", "forest", "cherry" });
        }
    }

    [Theory]
    [InlineData("""{"theme":"forest","themeX":{"id":"ocean","base":"glass"}}""", "forest", true)]          // stara aplikacja zmieniła motyw: base się nie zgadza i wygrywa theme
    [InlineData("""{"theme":"light","themeX":{"id":"ocean","base":"glass"}}""", "light", true)]
    [InlineData("""{"theme":"glass","themeX":{"id":"kosmos2027","base":"glass"}}""", "glass", false)]       // motyw z nowszej wersji
    [InlineData("""{"theme":"light","themeX":{"id":"kosmos2027","base":"light"}}""", "light", false)]
    [InlineData("""{"theme":"forest","themeX":{"id":"kosmos2027","base":"glass"}}""", "forest", true)]
    [InlineData("""{"theme":"glass","themeX":"ocean"}""", "glass", true)]                                    // zepsute themeX
    [InlineData("""{"theme":"glass","themeX":["ocean","glass"]}""", "glass", true)]
    [InlineData("""{"theme":"glass","themeX":7}""", "glass", true)]
    [InlineData("""{"theme":"glass","themeX":{}}""", "glass", true)]
    [InlineData("""{"theme":"glass","themeX":{"id":"ocean"}}""", "glass", true)]
    [InlineData("""{"theme":"glass","themeX":{"base":"glass"}}""", "glass", true)]
    [InlineData("""{"theme":"glass","themeX":{"id":5,"base":"glass"}}""", "glass", true)]
    [InlineData("""{"theme":"glass","themeX":{"id":"ocean","base":null}}""", "glass", true)]
    [InlineData("""{"themeX":{"id":"ocean","base":"glass"}}""", "", true)]                                   // bez theme: zostaje to, co na komputerze
    [InlineData("""{"theme":"glass","themeX":{"id":"custom","base":"glass"},"customTheme":{"ac":"czerwony"}}""", "custom", true)]
    public void ThemeXTylkoGdyPoprawne(string json, string shown, bool known)
    {
        var c = Read(json);
        Assert.Equal((shown, known), (c.Theme, c.ThemeKnown));
    }

    [Fact]
    public void NieznanyMotywNiePrzebudowujeOknaWKolko()
    {
        // okno: to, co już widać; każda zmiana mojego profilu przychodzi z tymi samymi ustawieniami
        (string Name, CustomTheme Custom) win = ("ocean", CustomTheme.Default);
        var builds = 0;
        void Event(string json, bool? ready = true)
        {
            var look = Themes.FromSettings(JsonDocument.Parse(json).RootElement, win.Custom)!.Value;
            if (Themes.ToShow(look, ready) is not { } id || !Themes.Differs(win.Name, win.Custom, id, look.Custom)) return;
            win = (id, look.Custom);
            builds++;
        }
        for (var i = 0; i < 5; i++) Event("""{"theme":"glass","themeX":{"id":"kosmos2027","base":"glass"}}""");
        Assert.Equal(("glass", 1), (win.Name, builds));
        for (var i = 0; i < 5; i++) Event("""{"theme":"kosmos2027"}""");
        Assert.Equal(1, builds);
        const string custom = """{"theme":"light","themeX":{"id":"custom","base":"light"},"customTheme":{"ac":"#0F766E","bg":"#DFE7D8"}}""";
        for (var i = 0; i < 5; i++) Event(custom); // wielkość liter w kolorach nie ma znaczenia
        Assert.Equal(("custom", 2), (win.Name, builds));
        Event(custom.Replace("#0F766E", "#0f766f")); // inne kolory = prawdziwa zmiana
        Assert.Equal(3, builds);
    }

    [Theory]
    [InlineData("""{"theme":"glass","themeX":{"id":"ocean","base":"glass"}}""", "ocean", "glass", null)]
    [InlineData("""{"theme":"light","themeX":{"id":"lod","base":"light"}}""", "lod", null, null)]
    [InlineData("""{"theme":"forest","themeX":null}""", "forest", "forest", "forest")]
    [InlineData("""{"theme":"light"}""", "light", null, null)]
    [InlineData("{}", null, null, null)]
    public void MotywZaleznieOdWersjiSerwera(string json, string? ready, string? old, string? unknown)
    {
        var c = Read(json);
        Assert.Equal((ready, old, unknown), (Themes.ToShow(c, true), Themes.ToShow(c, false), Themes.ToShow(c, null)));
    }

    [Theory]
    [InlineData("kosmos2027", "glass", false)]
    [InlineData("light", "light", true)]
    public void NieznanyMotywTylkoLokalnieGlass(string onAccount, string shown, bool known)
    {
        var st = JsonDocument.Parse($$"""{"theme":"{{onAccount}}","customTheme":{"ac":"#FF0000","bg":"#001122"},"appIcon":"tajna"}""").RootElement;
        var c = Themes.FromSettings(st)!.Value;
        Assert.Equal((shown, known), (c.Theme, c.ThemeKnown));
        Assert.Equal(new CustomTheme("#ff0000", "#001122"), c.Custom);
        Assert.Equal("domyslna", c.Icon);
        Assert.Equal("glass", Themes.Of("kosmos2027").Id);
    }

    [Fact]
    public void UstawieniaBezMotywuAlboZepsute()
    {
        Assert.Null(Themes.FromSettings(default));
        Assert.Equal("", Themes.FromSettings(JsonDocument.Parse("{}").RootElement)!.Value.Theme); // zostaje to, co na komputerze
        var c = Themes.FromSettings(JsonDocument.Parse("""{"theme":"glass","themeX":{"id":"custom","base":"glass"},"customTheme":{"ac":"czerwony"}}""").RootElement)!.Value;
        Assert.Equal(CustomTheme.Default, c.Custom);
        Assert.Equal("zlota", Themes.FromSettings(JsonDocument.Parse("""{"appIcon":"zlota"}""").RootElement)!.Value.Icon);
    }

    [Fact]
    public async Task ZapisUstawienNieGubiInnychAniNieznanegoMotywu()
    {
        // serwer podmienia całe settings i oddaje to, co dostał
        var (c, h) = Client(Info691, (_, b) => $$"""{"me":{"id":1,"username":"jan","settings":{{JsonDocument.Parse(b).RootElement.Prop("settings").GetRawText()}} } }""");
        c.Store.Load(new StateResponse { Me = new User { Id = 1, Settings = JsonDocument.Parse("""{"theme":"glass","themeX":{"id":"kosmos2027","base":"glass"},"cosNowego":{"a":1}}""").RootElement } });
        await Task.WhenAll(c.PatchSettings(new() { ["appIcon"] = "zlota" }), c.PatchSettings(new() { ["entranceMute"] = true }));
        var last = JsonDocument.Parse(h.Calls[^1].Body).RootElement.Prop("settings");
        Assert.Equal(2, h.Calls.Count);
        Assert.Equal(("glass", "kosmos2027"), (last.Str("theme"), last.Prop("themeX").Str("id"))); // zmiana ikony nie nadpisuje motywu z nowszej wersji
        Assert.Equal(1, last.Prop("cosNowego").Long("a"));
        Assert.Equal("zlota", last.Str("appIcon"));    // drugi zapis ma też pierwszy
        Assert.True(last.Bool("entranceMute"));
        Assert.Equal("kosmos2027", c.Store.Me.Settings.Prop("themeX").Str("id"));
        // świadomy wybór starego motywu: jeden PATCH, theme i themeX = null
        await c.PatchSettings(Themes.ToSettings("cherry"));
        last = JsonDocument.Parse(h.Calls[^1].Body).RootElement.Prop("settings");
        Assert.Equal(3, h.Calls.Count);
        Assert.Equal(("cherry", JsonValueKind.Null, "zlota"), (last.Str("theme"), last.GetProperty("themeX").ValueKind, last.Str("appIcon")));
    }

    [Fact]
    public async Task BladZapisuUstawienNieBlokujeNastepnego()
    {
        var first = true;
        var (c, h) = Client(Info691, (_, b) => { if (first) { first = false; throw new HttpRequestException("brak sieci"); } return """{"me":{"id":1,"settings":{"theme":"forest"}}}"""; });
        c.Store.Load(new StateResponse { Me = new User { Id = 1 } });
        await Assert.ThrowsAnyAsync<Exception>(() => c.PatchSettings(Themes.ToSettings("lawa")));
        await c.PatchSettings(Themes.ToSettings("forest"));
        Assert.Equal("forest", c.Store.Me.Settings.Str("theme"));
    }

    // ───────────── 6B profil na serwerze ─────────────

    [Fact]
    public void ProfilNaSerwerzeNaTleOgolnego()
    {
        var s = Make();
        var srv = s.ServerById(100)!;
        Assert.Same(s.U(2), s.ProfileOf(2, srv)); // nic osobnego = ta sama osoba
        Assert.False(ServerLook.HasOwn(s.MemberOf(srv, 2)));
        s.Apply(Ev("""{"t":"member_update","serverId":100,"member":{"userId":2,"roleIds":[],"bio":"tu jestem kapitanem","decor":"none","profileFx":"none","profileTheme":["#112233","#445566"]}}"""));
        var p = s.ProfileOf(2, srv)!;
        Assert.Equal("tu jestem kapitanem", p.Bio);
        Assert.Null(p.Decor);      // „none” = na tym serwerze bez ramki
        Assert.Null(p.ProfileFx);
        Assert.Equal(["#112233", "#445566"], p.ProfileTheme!);
        Assert.Equal("/uploads/a/ogolny.png", p.BannerImage); // baneru nie ruszano
        Assert.Null(s.DecorOf(2, srv));
        Assert.Equal("korona", s.DecorOf(2, null));
        Assert.Equal("ogólny opis", s.U(2)!.Bio); // oryginał bez zmian
        Assert.True(ServerLook.HasOwn(s.MemberOf(srv, 2)));
    }

    [Theory]
    [InlineData("\"bannerColor\":\"#abcdef\"", null, "#abcdef")] // sam kolor na serwerze zasłania ogólny obrazek
    [InlineData("\"banner\":\"/uploads/b/tu.png\"", "/uploads/b/tu.png", null)]
    [InlineData("\"banner\":\"/uploads/b/tu.png\",\"bannerColor\":\"#abcdef\"", "/uploads/b/tu.png", "#abcdef")]
    public void BanerLaczySieJakoCalosc(string fields, string? image, string? color)
    {
        var s = Make();
        s.Apply(Ev($$"""{"t":"member_update","serverId":100,"member":{"userId":2,{{fields}} } }"""));
        var p = s.ProfileOf(2, s.ServerById(100))!;
        Assert.Equal((image, color), (p.BannerImage, p.Banner));
    }

    [Fact]
    public void ZapisProfiluTylkoZmienionePola()
    {
        var was = new Member { UserId = 1, Bio = "stary", Decor = "korona", ProfileTheme = ["#112233", "#445566"] };
        Assert.Empty(ServerLook.Diff(was, was.Copy()));
        var now = was.Copy();
        now.Bio = "  "; now.Decor = "none"; now.ProfileTheme = null; now.NameStyle = new NameStyle(); now.Pronouns = "ona/jej ";
        Assert.Equal("""{"bio":null,"pronouns":"ona/jej","decor":"none","profileTheme":null,"nameStyle":{"font":"default","colors":null,"fx":"none"}}""", JsonSerializer.Serialize(ServerLook.Diff(was, now), Json.Options));
        Assert.Equal("""{"nameStyle":null}""", JsonSerializer.Serialize(ServerLook.Diff(new Member { NameStyle = new NameStyle() }, new Member()), Json.Options));
    }

    [Fact]
    public async Task AdresyProfiluNaSerwerze()
    {
        var (c, h) = Client(Info691, (_, _) => """{"userId":1,"bio":"hej"}""");
        Assert.Equal("hej", (await c.Api.PatchServerProfile(100, new() { ["bio"] = "hej" })).Bio);
        await c.Api.ClearMemberProfile(100, 3);
        Assert.Equal(("PATCH", "/api/v1/servers/100/members/@me/profile", """{"bio":"hej"}"""), h.Calls[0]);
        Assert.Equal(("DELETE", "/api/v1/servers/100/members/3/profile"), (h.Calls[1].Method, h.Calls[1].Path));
    }
}
