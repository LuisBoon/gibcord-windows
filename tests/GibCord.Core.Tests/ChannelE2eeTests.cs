using System.Text.Json;
using GibCord.Core.E2ee;

namespace GibCord.Core.Tests;

/// <summary>
/// 6.8: szyfrowane kanały głosowe serwera (wariant „11A”) — rozpoznanie kanału z flagą e2ee, wejście z szyfrowaniem
/// i wymiana klucza na kanale (ten sam protokół co w grupach: klucz tylko dla osób w pokoju, nowy klucz po wyjściu kogoś).
/// </summary>
public class ChannelE2eeTests
{
    const long Me = 1, Ola = 2, Ewa = 3, Jan = 9;
    const long Srv = 10, Ogolne = 100, Tajny = 101, Pogaduchy = 102, StaryKanal = 103, DmOla = 200, Grupa = 201;

    static GibCordClient Client()
    {
        var c = new GibCordClient(new Uri("https://gibcord.pl"), new MemoryTokenStore("t"), null, a => a());
        c.Store.Load(new StateResponse
        {
            Me = new User { Id = Me },
            Servers =
            [
                new Server
                {
                    Id = Srv, Name = "Ekipa", OwnerId = Me,
                    Channels =
                    [
                        new Channel { Id = Ogolne, ServerId = Srv, Type = "text", Name = "ogólne" },
                        new Channel { Id = Tajny, ServerId = Srv, Type = "voice", Name = "Narada", E2ee = true },
                        new Channel { Id = Pogaduchy, ServerId = Srv, Type = "voice", Name = "Pogaduchy", E2ee = false },
                    ],
                },
            ],
            Dms = [new Dm { Id = DmOla, UserIds = [Me, Ola] }, new Dm { Id = Grupa, Type = "group", UserIds = [Me, Ola, Ewa] }],
        });
        return c;
    }

    [Fact]
    public void FlagaE2eeZSerwera()
    {
        var on = Json.Deserialize<Channel>("{\"id\":5,\"serverId\":1,\"type\":\"voice\",\"name\":\"Narada\",\"e2ee\":true}")!;
        var off = Json.Deserialize<Channel>("{\"id\":6,\"serverId\":1,\"type\":\"voice\",\"name\":\"Pogaduchy\",\"e2ee\":false}")!;
        var old = Json.Deserialize<Channel>("{\"id\":7,\"serverId\":1,\"type\":\"voice\",\"name\":\"Stary\"}")!; // serwer sprzed 6.8
        var text = Json.Deserialize<Channel>("{\"id\":8,\"serverId\":1,\"type\":\"text\",\"name\":\"ogólne\",\"e2ee\":true}")!;
        Assert.True(on.IsE2ee);
        Assert.False(off.IsE2ee);
        Assert.False(old.IsE2ee);
        Assert.Null(old.E2ee);
        Assert.False(text.IsE2ee); // szyfruje się tylko głos — kanał tekstowy zostaje zwykły
        Assert.Contains("\"e2ee\":true", JsonSerializer.Serialize(on, Json.Options));
    }

    [Fact]
    public void RozpoznanieKanaluSzyfrowanego()
    {
        var c = Client();
        // voice_join z e2ee:true: rozmowy prywatne i grupy (jak od 6.4) oraz kanał serwera z włączonym szyfrowaniem
        Assert.True(c.WantsE2ee(DmOla));
        Assert.True(c.WantsE2ee(Grupa));
        Assert.True(c.WantsE2ee(Tajny));
        Assert.False(c.WantsE2ee(Pogaduchy));
        Assert.False(c.WantsE2ee(Ogolne));
        Assert.True(c.ChannelE2ee(Tajny));
        Assert.False(c.ChannelE2ee(Pogaduchy));
        Assert.False(c.ChannelE2ee(DmOla)); // kłódka rozmów prywatnych idzie z voice_state, nie z flagi kanału
        Assert.True(c.ServerKnowsChannelE2ee(Srv));

        // wymiana klucza: kanał serwera jak grupa (nowy klucz po wyjściu osoby), „hi” tylko do osób w pokoju (nie do całego serwera)
        Assert.Equal((true, (IReadOnlyCollection<long>?)null), c.E2eeRoomKind(Tajny));
        var (g1, m1) = c.E2eeRoomKind(DmOla);
        Assert.False(g1);
        Assert.Equal([Me, Ola], m1!);
        Assert.True(c.E2eeRoomKind(Grupa).Group);

        // zmiana flagi przychodzi zwykłym zdarzeniem kanału
        c.Store.Apply(new GatewayEvent("channel_update", JsonSerializer.SerializeToElement(new { channel = new { id = Pogaduchy, serverId = Srv, type = "voice", name = "Pogaduchy", e2ee = true } }, Json.Options)));
        Assert.True(c.ChannelE2ee(Pogaduchy));
        Assert.True(c.WantsE2ee(Pogaduchy));
        c.Store.Apply(new GatewayEvent("channel_update", JsonSerializer.SerializeToElement(new { channel = new { id = Tajny, serverId = Srv, type = "voice", name = "Narada", e2ee = false } }, Json.Options)));
        Assert.False(c.ChannelE2ee(Tajny));
        Assert.False(c.WantsE2ee(Tajny));

        // flagę wyłączono, ale trwająca rozmowa dalej jest szyfrowana (zmiana działa od następnej rozmowy) — wchodzimy z szyfrowaniem
        c.Store.Apply(new GatewayEvent("voice_state", JsonSerializer.SerializeToElement(new { channelId = Tajny, members = new[] { new { userId = Ola } }, e2ee = true })));
        Assert.True(c.CallEncrypted(Tajny));
        Assert.True(c.WantsE2ee(Tajny));
        // rozmowa się skończyła (pusty pokój) — następna już bez szyfrowania
        c.Store.Apply(new GatewayEvent("voice_state", JsonSerializer.SerializeToElement(new { channelId = Tajny, members = Array.Empty<object>(), e2ee = false })));
        Assert.False(c.CallEncrypted(Tajny));
        Assert.False(c.WantsE2ee(Tajny));
    }

    [Fact]
    public void StarySerwerBezPolaE2ee()
    {
        var c = Client();
        c.Store.Apply(new GatewayEvent("channel_create", JsonSerializer.SerializeToElement(new { channel = new { id = StaryKanal, serverId = Srv, type = "voice", name = "Stary" } }, Json.Options)));
        Assert.False(c.WantsE2ee(StaryKanal)); // wszystko jak dziś
        Assert.False(c.ChannelE2ee(StaryKanal));
        var old = new GibCordClient(new Uri("https://gibcord.pl"), new MemoryTokenStore("t"), null, a => a());
        old.Store.Load(new StateResponse { Me = new User { Id = Me }, Servers = [new Server { Id = Srv, Channels = [new Channel { Id = StaryKanal, ServerId = Srv, Type = "voice", Name = "Stary" }] }] });
        Assert.False(old.ServerKnowsChannelE2ee(Srv)); // przełącznika w ustawieniach kanału nie pokazujemy
    }

    // ── wymiana klucza na kanale serwera: serwer-atrapa jak w E2eeProtocolTests (e2ee_send → e2ee_msg tylko do osób w pokoju) ──

    sealed class Room
    {
        public readonly object Lock = new();
        public readonly HashSet<long> In = [];
        public readonly Dictionary<long, E2eeCall> Calls = [];
        public readonly Dictionary<long, List<E2eeDeviceInfo>> Devices = [];
        public readonly List<(long From, long To, string Kind)> Log = [];
        public readonly Dictionary<long, Task> Queue = [];

        public E2eeCall Join(GibCordClient c, long uid, long cid)
        {
            var key = E2eeCrypto.NewKey();
            var dev = new E2eeDevice(E2eeCrypto.NewDeviceId(), key);
            lock (Lock) { Devices[uid] = [new E2eeDeviceInfo { Dev = dev.Dev, Pub = dev.Pub, At = Environment.TickCount64 }]; In.Add(uid); }
            var (group, _) = c.E2eeRoomKind(cid); // ta sama decyzja co w aplikacji (ClientE2ee.OnMedia)
            var call = new E2eeCall(cid, uid, group, dev, new Net(this, uid), () => { lock (Lock) return In.ToList(); })
            {
                ReqAfter = TimeSpan.FromMilliseconds(250), SwitchAfter = TimeSpan.FromMilliseconds(150), WaitingFor = TimeSpan.FromMilliseconds(400),
            };
            lock (Lock) Calls[uid] = call;
            return call;
        }

        public void Leave(long uid) { lock (Lock) { In.Remove(uid); Calls.Remove(uid, out var c); c?.Dispose(); } }
        public async Task Changed() { List<E2eeCall> all; lock (Lock) all = [.. Calls.Values]; foreach (var c in all) await c.OnRoomChanged(); }

        sealed class Net(Room r, long me) : IE2eeTransport
        {
            public Task Send(object frame)
            {
                var f = JsonSerializer.SerializeToElement(frame);
                var to = f.GetProperty("to").GetInt64();
                E2eeCall? target;
                lock (r.Lock) { r.Log.Add((me, to, f.GetProperty("kind").GetString()!)); r.Calls.TryGetValue(to, out target); if (!r.In.Contains(to)) target = null; }
                if (target is null) return Task.CompletedTask;
                var msg = JsonSerializer.SerializeToElement(new
                {
                    t = "e2ee_msg", call = f.GetProperty("call").GetInt64(), from = me, fromDev = f.GetProperty("fromDev").GetString(),
                    dev = f.TryGetProperty("dev", out var d) ? d.GetString() : null, kind = f.GetProperty("kind").GetString(),
                    box = f.TryGetProperty("box", out var b) ? b : default(JsonElement?),
                });
                lock (r.Lock) r.Queue[to] = r.Queue.GetValueOrDefault(to, Task.CompletedTask).ContinueWith(async _ => { await Task.Delay(5); await target.OnMessage(msg); }, TaskScheduler.Default).Unwrap();
                return Task.CompletedTask;
            }

            public Task<Dictionary<long, List<E2eeDeviceInfo>>> Devices(IReadOnlyCollection<long> uids)
            {
                lock (r.Lock) return Task.FromResult(uids.Where(r.Devices.ContainsKey).ToDictionary(u => u, u => r.Devices[u].ToList()));
            }
        }
    }

    static async Task<bool> Until(Func<bool> ok, int ms = 4000)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { if (ok()) return true; await Task.Delay(20); }
        return ok();
    }

    [Fact]
    public async Task WymianaKluczaNaKanaleSerwera()
    {
        var c = Client();
        var r = new Room();
        // Jan (9) jest na serwerze, ale nie wszedł na kanał — nie może dostać żadnej ramki szyfrowania
        var ja = r.Join(c, Me, Tajny);
        await ja.Start([], c.E2eeRoomKind(Tajny).Members);
        Assert.Equal(E2eeStatus.Active, ja.Status); // sam na kanale — losuję klucz
        var ola = r.Join(c, Ola, Tajny);
        await r.Changed();
        await ola.Start([Me], c.E2eeRoomKind(Tajny).Members);
        Assert.True(await Until(() => ola.Key == ja.Key), "Ola dostaje klucz od lidera");
        var ewa = r.Join(c, Ewa, Tajny);
        await r.Changed();
        await ewa.Start([Me, Ola], c.E2eeRoomKind(Tajny).Members);
        Assert.True(await Until(() => ewa.Key == ja.Key && ewa.PeerDevice(Ola) == ola.Device.Dev), "Ewa ma klucz i zna urządzenia osób w pokoju");
        Assert.Equal(await ja.SafetyCode(), await ola.SafetyCode());
        Assert.Equal(await ja.SafetyCode(), await ewa.SafetyCode());
        lock (r.Lock) Assert.DoesNotContain(r.Log, x => x.To == Jan); // „hi” nie idzie do całego serwera

        // Ewa wychodzi z kanału → lider losuje nowy klucz (jak w grupie), Ewa go nie zna
        var old = ja.Key!;
        r.Leave(Ewa);
        await r.Changed();
        Assert.True(await Until(() => ja.Key is { Index: 1 } && ola.Key == ja.Key), "nowy klucz nr 1 po wyjściu osoby z kanału");
        Assert.NotEqual(old.Key, ja.Key!.Key);
        Assert.Equal(old, ewa.Key);
    }

    [Fact]
    public async Task KluczNieOdOsobySpozaKanalu()
    {
        // 6.7.1 także na kanale: osoba z serwera, której nie ma w pokoju, nie dostaje klucza i nie może podsunąć swojego
        var c = Client();
        var r = new Room();
        var ja = r.Join(c, Me, Tajny);
        await ja.Start([]);
        var jan = new E2eeDevice(E2eeCrypto.NewDeviceId(), E2eeCrypto.NewKey());
        lock (r.Lock) r.Devices[Jan] = [new E2eeDeviceInfo { Dev = jan.Dev, Pub = jan.Pub, At = Environment.TickCount64 }];
        foreach (var kind in new[] { "hi", "req", "req" })
            await ja.OnMessage(JsonSerializer.SerializeToElement(new { t = "e2ee_msg", call = Tajny, from = Jan, fromDev = jan.Dev, dev = (string?)null, kind }));
        lock (r.Lock) Assert.DoesNotContain(r.Log, x => x.To == Jan);
        var box = E2eeCrypto.Seal(jan.Key, ja.Device.Pub, E2eeCrypto.Info(Tajny, Jan, jan.Dev, Me, ja.Device.Dev), E2eeCrypto.KeyPayload(E2eeCrypto.NewCallKey(), 1));
        var key = ja.Key;
        await ja.OnMessage(JsonSerializer.SerializeToElement(new { t = "e2ee_msg", call = Tajny, from = Jan, fromDev = jan.Dev, dev = ja.Device.Dev, kind = "key", box = new { iv = box.Iv, ct = box.Ct } }));
        Assert.Equal(key, ja.Key);
        Assert.Null(ja.Pending);
    }
}

/// <summary>
/// 6.8 na żywo (kopia testowa serwera 6.8, GC_TEST_URL; LiveKit niepotrzebny): włączenie szyfrowania kanału z aplikacji,
/// zmiana flagi u drugiej osoby, wejście z e2ee:true, a przy nieaktualnej fladze — 426 e2ee_required i jedno ponowne wejście z szyfrowaniem.
/// Serwer bez features.e2eeChannels — test się pomija.
/// </summary>
public sealed class ChannelE2eeLiveTests
{
    [Fact]
    public async Task SzyfrowanyKanalNaZywo()
    {
        var env = Environment.GetEnvironmentVariable("GC_TEST_URL");
        if (string.IsNullOrEmpty(env)) return;
        var l = new object();
        GibCordClient New() => new(new Uri(env), new MemoryTokenStore(), null, x => { lock (l) x(); });
        await using var jan = New();
        await using var ola = New();
        var tag = Guid.NewGuid().ToString("N")[..6];
        await LiveUser.Register(jan, "kj" + tag, "Jan");
        await LiveUser.Register(ola, "ko" + tag, "Ola");
        await jan.Start(); await ola.Start();
        async Task Until(Func<bool> ok, string what, int ms = 10000)
        {
            var end = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < end) { lock (l) if (ok()) return; await Task.Delay(50); }
            Assert.Fail("Nie doczekano się: " + what);
        }
        await Until(() => jan.Store.Loaded && ola.Store.Loaded && jan.Status == GatewayStatus.Connected && ola.Status == GatewayStatus.Connected, "połączenie");
        if (jan.Info?.Has("e2eeChannels") != true) return; // serwer sprzed 6.8
        var srv = await jan.Api.CreateServer("Narady " + tag);
        await ola.Api.JoinInvite(await jan.Api.CreateInvite(srv.Id));
        var made = await jan.Api.PostJson($"servers/{srv.Id}/channels", new { name = "Narada", type = "voice" });
        var cid = made.Long("id")!.Value;
        await Until(() => ola.Store.ChannelById(cid) is { E2ee: false }, "nowy kanał głosowy z polem e2ee u Oli");
        Assert.True(jan.ServerKnowsChannelE2ee(srv.Id));
        Assert.False(ola.WantsE2ee(cid));

        // Jan włącza szyfrowanie — zmiana przychodzi zwykłym zdarzeniem kanału
        await jan.SetChannelE2ee(cid, true);
        await Until(() => ola.ChannelE2ee(cid) && jan.ChannelE2ee(cid), "kłódka u obu (channel_update)");
        var infoJan = new List<string>();
        jan.VoiceInfo += (m, _) => infoJan.Add(m);
        await jan.JoinVoice(cid);
        await Until(() => (jan.Store.Voice.GetValueOrDefault(cid)?.Any(m => m.UserId == jan.Store.Me.Id) ?? false) && ola.Store.VoiceE2ee.Contains(cid), "Jan na kanale, rozmowa szyfrowana (voice_state e2ee)");
        Assert.Empty(infoJan);

        // Ola ma nieaktualny stan (jakby nie doszło channel_update ani voice_state) — serwer odpowiada 426, aplikacja wchodzi jeszcze raz z szyfrowaniem
        var diag = new List<string>(); var infoOla = new List<string>();
        ola.Diag += m => { lock (diag) diag.Add(m); };
        ola.VoiceInfo += (m, _) => infoOla.Add(m);
        lock (l) { ola.Store.ChannelById(cid)!.E2ee = false; ola.Store.VoiceE2ee.Remove(cid); }
        Assert.False(ola.WantsE2ee(cid));
        await ola.JoinVoice(cid);
        await Until(() => jan.Store.Voice.GetValueOrDefault(cid)?.Any(m => m.UserId == ola.Store.Me.Id) ?? false, "Ola na kanale po ponownym wejściu z szyfrowaniem");
        lock (diag) Assert.Contains(diag, m => m.Contains("wymaga szyfrowania"));
        Assert.Empty(infoOla); // bez komunikatu o błędzie
        Assert.Equal(cid, ola.VoiceChannelId);
        await ola.LeaveVoice();
        await jan.LeaveVoice();
        await Until(() => !jan.Store.VoiceE2ee.Contains(cid), "pusty kanał — koniec szyfrowanej rozmowy");

        // wyłączenie: od następnej rozmowy bez szyfrowania
        await jan.SetChannelE2ee(cid, false);
        await Until(() => !ola.ChannelE2ee(cid), "flaga wyłączona u Oli");
        Assert.False(ola.WantsE2ee(cid));
    }
}
