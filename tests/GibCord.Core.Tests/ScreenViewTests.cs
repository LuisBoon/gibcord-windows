using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GibCord.Core.Voice;
using LiveKit.Proto;
using Xunit;

namespace GibCord.Core.Tests;

/// <summary>6.6.2: warstwa oglądanej transmisji zależna od wielkości obrazu na ekranie.</summary>
public sealed class ScreenViewTests
{
    [Fact]
    public void ProgiWysokosci()
    {
        Assert.Equal(VideoQuality.Low, ScreenViewPicker.For(0));
        Assert.Equal(VideoQuality.Low, ScreenViewPicker.For(300));
        Assert.Equal(VideoQuality.Low, ScreenViewPicker.For(540));
        Assert.Equal(VideoQuality.Medium, ScreenViewPicker.For(541));
        Assert.Equal(VideoQuality.Medium, ScreenViewPicker.For(1000));
        Assert.Equal(VideoQuality.High, ScreenViewPicker.For(1001));
        Assert.Equal(VideoQuality.High, ScreenViewPicker.For(2160));
    }

    [Fact]
    public void ObrazWpasowanyWRamke()
    {
        Assert.Equal(562, ScreenViewPicker.Fitted(1000, 1150, 1920, 1080)); // wąska, wysoka ramka: obraz 16:9 niższy niż ramka
        Assert.Equal(1080, ScreenViewPicker.Fitted(2400, 1080, 1920, 1080)); // szeroka ramka: liczy się wysokość ramki
        Assert.Equal(900, ScreenViewPicker.Fitted(1600, 900, 0, 0));          // jeszcze bez klatki: wysokość ramki
        Assert.Equal(0, ScreenViewPicker.Fitted(0, 0, 1920, 1080));
    }

    [Fact]
    public void WDolPoDwochSekundachWGoreOdRazu()
    {
        var v = new ScreenViewPicker();
        Assert.Equal(VideoQuality.High, v.Current);
        v.Report("scena", 300, 0);
        Assert.False(v.Update(0));
        Assert.False(v.Update(1999));
        Assert.Equal(VideoQuality.High, v.Current);
        v.Report("scena", 300, 2000);
        Assert.True(v.Update(2000));
        Assert.Equal(VideoQuality.Low, v.Current);
        v.Report("scena", 1200, 2100);           // pełny ekran
        Assert.True(v.Update(2100));
        Assert.Equal(VideoQuality.High, v.Current);
    }

    [Fact]
    public void KrotkieZmniejszenieNieZmieniaWarstwy()
    {
        var v = new ScreenViewPicker();
        v.Report("scena", 300, 0); v.Update(0);   // przeciąganie okna…
        v.Report("scena", 1200, 1000);           // …i z powrotem duże
        Assert.False(v.Update(1000));
        v.Report("scena", 1200, 2500);
        Assert.False(v.Update(2500));
        Assert.Equal(VideoQuality.High, v.Current);
    }

    [Fact]
    public void BrakZgloszenJakNiewidoczne()
    {
        var v = new ScreenViewPicker();
        v.Report("scena", 1200, 0);
        Assert.False(v.Update(1000));            // świeże
        Assert.False(v.Update(1600));            // przeterminowane → czekamy 2 s
        Assert.True(v.Update(3600));
        Assert.Equal(VideoQuality.Low, v.Current);
    }

    [Fact]
    public void NajwiekszyZWidokow()
    {
        var v = new ScreenViewPicker();
        v.Report("scena", 300, 0);
        v.Report("okienko", 800, 0);
        v.Update(0);
        v.Report("scena", 300, 2000); v.Report("okienko", 800, 2000);
        Assert.True(v.Update(2000));
        Assert.Equal(VideoQuality.Medium, v.Current);
    }
}

/// <summary>Na żywo (GC_LK_URL): A nadaje ekran 1920×1080 w warstwach, B ogląda i zgłasza wielkość obrazu — serwer ma przysłać mniejszą warstwę.</summary>
public sealed class ScreenViewLiveTests
{
    static readonly string Url = Environment.GetEnvironmentVariable("GC_LK_URL") ?? "";
    static readonly string Key = Environment.GetEnvironmentVariable("GC_LK_KEY") ?? "devkey";
    static readonly string Secret = Environment.GetEnvironmentVariable("GC_LK_SECRET") ?? "secret";

    static string Token(string identity, string room)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var head = B64(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = Key, ["sub"] = identity, ["name"] = "Test " + identity, ["nbf"] = now - 10, ["exp"] = now + 600,
            ["video"] = new Dictionary<string, object> { ["room"] = room, ["roomJoin"] = true, ["canPublish"] = true, ["canSubscribe"] = true, ["canPublishData"] = true },
        }));
        var sig = B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(head + "." + body)));
        return head + "." + body + "." + sig;
    }

    static async Task<bool> Until(Func<bool> ok, int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { if (ok()) return true; await Task.Delay(100); }
        return ok();
    }

    [VoiceFact]
    public async Task MalyPodgladDostajeNizszaWarstwe()
    {
        var cid = Random.Shared.NextInt64(100000, 999999);
        var room = $"vt-{cid}";
        await using var a = new VoiceEngine();
        await using var b = new VoiceEngine();
        await a.ConnectAsync(new VoiceMedia(cid, Url, Token("31", room), room, "31"), 64, true, false);
        await b.ConnectAsync(new VoiceMedia(cid, Url, Token("32", room), room, "32"), 64, true, false);
        const int W = 1920, H = 1080;
        var push = await a.StartScreenShare(W, H, 15, false);
        Assert.NotNull(push);
        using var cts = new CancellationTokenSource();
        var frames = Task.Run(async () =>
        {
            var px = new byte[W * H * 4];
            var n = 0;
            while (!cts.IsCancellationRequested)
            {
                n++;
                // kolorowe pasy przesuwane co klatkę — obraz „żywy”, więc koder wysyła wszystkie warstwy
                for (var y = 0; y < H; y += 8)
                {
                    var c = (byte)((y / 8 + n) * 37);
                    px.AsSpan(y * W * 4, W * 4 * 8).Fill(c);
                }
                push!(px, W, H);
                await Task.Delay(66);
            }
        });
        try
        {
            b.Watch(31);
            VideoFeed? feed = null;
            var full = await Until(() => (feed = b.Feeds.FirstOrDefault(f => f.Screen && f.UserId == 31)) is { Height: >= H }, 25000);
            Assert.True(full, $"B nie dostał pełnej warstwy (wysokość {feed?.Height})");

            // mały podgląd (300 px): przez pierwsze 2 s bez zmiany, potem niższa warstwa
            var t0 = Environment.TickCount64;
            using var rep = new CancellationTokenSource();
            var size = 300;
            var reporter = Task.Run(async () => { while (!rep.IsCancellationRequested) { b.ReportScreenView(31, "test", size); await Task.Delay(66); } });
            await Task.Delay(1000);
            Assert.Equal("high", b.ScreenLayer(31));
            // 6.9.2: ekran idzie w jednej warstwie (bez simulcastu — koder programowy), więc o niższą warstwę prosimy, ale obraz zostaje pełny i dalej płynie
            var low = await Until(() => b.ScreenLayer(31) == "low", 15000);
            Assert.True(low, $"Mały podgląd: oczekiwano prośby o niższą warstwę, jest {b.ScreenLayer(31)} po {Environment.TickCount64 - t0} ms");
            var stillFull = await Until(() => feed!.Height >= H, 5000);
            Assert.True(stillFull, $"Jedna warstwa: obraz powinien zostać pełny ({feed!.Height}px)");

            // pełny ekran: prośba od razu, obraz wraca do pełnej warstwy
            size = 1440;
            await Task.Delay(300);
            Assert.Equal("high", b.ScreenLayer(31));
            var back = await Until(() => feed!.Height >= H, 15000);
            Assert.True(back, $"Po powiększeniu obraz nie wrócił do pełnej warstwy ({feed!.Height}px)");

            // przestajemy zgłaszać (np. przejście na kanał tekstowy) → po chwili najniższa
            rep.Cancel(); await reporter;
            var hidden = await Until(() => b.ScreenLayer(31) == "low", 15000);
            Assert.True(hidden, $"Obraz niewidoczny: oczekiwano prośby o najniższą warstwę ({b.ScreenLayer(31)} / {feed!.Height}px)");
        }
        finally
        {
            cts.Cancel();
            await frames;
        }
    }
}
