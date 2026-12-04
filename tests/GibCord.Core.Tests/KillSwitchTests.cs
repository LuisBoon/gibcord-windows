using System.Net;
using System.Text;
using System.Text.Json;
using GibCord.Core.Voice;

namespace GibCord.Core.Tests;

/// <summary>
/// 6.10.2: zdalne wyłączniki z panelu (gpuEncode, videoPlayer). Funkcja wyłączona tylko, gdy serwer WPROST poda false —
/// stary serwer (bez flagi), brak odpowiedzi albo błąd serwera niczego nie wyłączają. Odświeżanie /api/info w tle i przed transmisją.
/// </summary>
public sealed class KillSwitchTests
{
    static Info InfoFrom(string featuresJson) => JsonSerializer.Deserialize<Info>($$"""{"version":"6.9.3","features":{{featuresJson}}}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void WylaczoneTylkoGdySerwerWprostPodajeFalse()
    {
        var i = InfoFrom("""{"gpuEncode":false,"videoPlayer":true,"inna":"false","zero":0,"nic":null}""");
        Assert.True(i.Off("gpuEncode"));
        Assert.False(i.Off("videoPlayer"));
        Assert.False(i.Off("inna"));   // tekst „false” to nie false
        Assert.False(i.Off("zero"));
        Assert.False(i.Off("nic"));
        Assert.False(i.Off("brak"));   // serwer sprzed 6.9.3 nie zna flagi — włączone
        Assert.Equal("gpuEncode", i.OffList);
        Assert.Equal("", InfoFrom("""{"gpuEncode":true}""").OffList);
        Assert.Equal("gpuEncode,videoPlayer", InfoFrom("""{"videoPlayer":false,"sfu":true,"gpuEncode":false}""").OffList);
    }

    [Fact]
    public void WyborKoderaZWylacznikiem()
    {
        Assert.Equal(new ScreenEncoderDecision(false, ScreenEncoderChoice.ReasonRemote), ScreenEncoderChoice.Decide("auto", 0, remoteOff: true));
        Assert.Equal(new ScreenEncoderDecision(false, ScreenEncoderChoice.ReasonRemote), ScreenEncoderChoice.Decide(null, ScreenEncoderChoice.MaxFailures, remoteOff: true));
        Assert.Equal(new ScreenEncoderDecision(false, ScreenEncoderChoice.ReasonSetting), ScreenEncoderChoice.Decide("cpu", 0, remoteOff: true)); // własny wybór osoby zostaje powodem
        Assert.Equal(new ScreenEncoderDecision(true, ScreenEncoderChoice.ReasonAuto), ScreenEncoderChoice.Decide("auto", 0, remoteOff: false));
        Assert.Equal(new ScreenEncoderDecision(true, ScreenEncoderChoice.ReasonAuto), ScreenEncoderChoice.Decide("auto", 0)); // domyślnie bez wyłącznika
        Assert.Equal("wylaczone-zdalnie", ScreenEncoderChoice.ReasonRemote);
    }

    [Fact]
    public void TrybPokazowyBezSerwera()
    {
        var c = new GibCordClient(new Uri("https://gibcord.pl"), new MemoryTokenStore("demo"), null, a => a()) { Offline = true };
        Assert.False(c.RemoteOff(GibCordClient.SwitchGpuEncode));
        c.DemoOff.Add(GibCordClient.SwitchGpuEncode);
        Assert.True(c.RemoteOff(GibCordClient.SwitchGpuEncode));
        Assert.False(c.RemoteOff(GibCordClient.SwitchVideoPlayer));
        Assert.True(c.Feature("cokolwiek")); // tryb pokazowy: zwykłe funkcje dalej „są”
    }

    /// <summary>Udawany serwer: /api/v1/info z podanymi features (albo błąd 500), liczy zapytania.</summary>
    sealed class FakeInfo : HttpMessageHandler
    {
        public string? Features = """{"gpuEncode":true,"videoPlayer":true}""";
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (!req.RequestUri!.AbsolutePath.EndsWith("/info")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            Interlocked.Increment(ref Calls);
            if (Features is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"error":"x"}""", Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"name":"GibCord 2.0","version":"6.9.3","season":"winter","features":{{Features}}}""", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task OdswiezanieInfoWidziZmianeWylacznika()
    {
        var h = new FakeInfo();
        var changed = 0;
        var c = new GibCordClient(new Uri("http://127.0.0.1:9"), new MemoryTokenStore("jan-token"), null, a => a(), h);
        c.FeaturesChanged += () => changed++;
        Assert.False(c.RemoteOff(GibCordClient.SwitchGpuEncode)); // bez danych z serwera — włączone

        Assert.True(await c.RefreshInfo());
        Assert.False(c.RemoteOff(GibCordClient.SwitchGpuEncode));
        Assert.Equal(0, changed);

        h.Features = """{"gpuEncode":false,"videoPlayer":true}""";
        Assert.True(await c.RefreshInfo());
        Assert.True(c.RemoteOff(GibCordClient.SwitchGpuEncode));
        Assert.False(c.RemoteOff(GibCordClient.SwitchVideoPlayer));
        Assert.Equal(1, changed);

        Assert.True(await c.RefreshInfo()); // bez zmian — bez zdarzenia
        Assert.Equal(1, changed);

        h.Features = null; // serwer chwilowo nie działa — zostaje poprzedni stan
        Assert.False(await c.RefreshInfo());
        Assert.True(c.RemoteOff(GibCordClient.SwitchGpuEncode));

        h.Features = """{"sfu":true}"""; // starszy serwer (bez flag) — wszystko włączone
        Assert.True(await c.RefreshInfo());
        Assert.False(c.RemoteOff(GibCordClient.SwitchGpuEncode));
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task PrzedTransmisjaOdswiezaTylkoStareInfo()
    {
        var h = new FakeInfo();
        var c = new GibCordClient(new Uri("http://127.0.0.1:9"), new MemoryTokenStore("jan-token"), null, a => a(), h);
        await c.FreshInfo(15_000, 1500); // brak danych — pobiera
        Assert.Equal(1, h.Calls);
        await c.FreshInfo(15_000, 1500); // świeże — bez zapytania
        Assert.Equal(1, h.Calls);
        h.Features = """{"gpuEncode":false}""";
        await c.FreshInfo(0, 1500); // „starsze niż 0 ms” — pobiera
        Assert.Equal(2, h.Calls);
        Assert.True(c.RemoteOff(GibCordClient.SwitchGpuEncode));
        var noToken = new GibCordClient(new Uri("http://127.0.0.1:9"), new MemoryTokenStore(), null, a => a(), h);
        await noToken.FreshInfo(0, 1500); // niezalogowany — nic
        Assert.Equal(2, h.Calls);
    }
}
