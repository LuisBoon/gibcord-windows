using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GibCord.Core.Voice;

namespace GibCord.Core.Tests;

/// <summary>6.10: transmisja kodowana kartą graficzną — ramki Annex-B, wybór drogi i sterowanie koderem (bez Windowsa).</summary>
public sealed class ScreenEncodingTests
{
    static byte[] Nal(int type, params byte[] body) => [(byte)(0x60 | type), .. body];
    static byte[] Au(params byte[][] nals)
    {
        var o = new List<byte>();
        var first = true;
        foreach (var n in nals) { o.AddRange(first ? [0, 0, 0, 1] : [0, 0, 1]); o.AddRange(n); first = false; }
        return [.. o];
    }
    static int[] Types(byte[] au) => [.. H264AnnexB.Split(au).Select(n => n.Type)];

    [Fact]
    public void PodzialNaNalZTrzyIczterobajtowymStartem()
    {
        var au = Au(Nal(9, 0xf0), Nal(7, 0x42, 0xe0, 0x1f), Nal(8, 0xce, 0x38), Nal(5, 0x88, 0x84, 0x00, 0x03, 0x01));
        var n = H264AnnexB.Split(au);
        Assert.Equal([9, 7, 8, 5], n.Select(x => x.Type));
        // treść IDR bez start code, z zerami w środku (00 03 — ochrona przed udawanym start code) i bez obcinania
        Assert.Equal(new byte[] { 0x65, 0x88, 0x84, 0x00, 0x03, 0x01 }, au.AsSpan(n[3].Start, n[3].Length).ToArray());
        Assert.True(H264AnnexB.HasIdr(au));
        Assert.False(H264AnnexB.HasIdr(Au(Nal(1, 0x9a))));
        Assert.Empty(H264AnnexB.Split([]));
        Assert.Empty(H264AnnexB.Split([1, 2, 3, 4]));
    }

    [Fact]
    public void ZeraNaKoncuNalNieNaleząDoNiego()
    {
        // 4-bajtowy start code następnego NAL i trailing_zero_8bits
        byte[] au = [0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 0, 1, 0x68, 0xce, 0, 0];
        var n = H264AnnexB.Split(au);
        Assert.Equal(2, n.Count);
        Assert.Equal(2, n[0].Length);
        Assert.Equal(2, n[1].Length);
    }

    [Fact]
    public void KlatkaKluczowaDostajeSpsIPpsZPamieci()
    {
        var ps = new H264Params();
        var sps = Nal(7, 0x42, 0xe0, 0x1f); var pps = Nal(8, 0xce, 0x38);
        // pierwsza IDR z SPS/PPS, AUD i SEI
        var first = H264AnnexB.Prepare(Au(Nal(9, 0xf0), sps, pps, Nal(6, 5, 1, 2), Nal(5, 0x88, 0x80)), ps, out var key1);
        Assert.True(key1);
        Assert.Equal([7, 8, 5], Types(first!));
        Assert.True(ps.Ready);
        // klatka pośrednia: bez dokładania
        var delta = H264AnnexB.Prepare(Au(Nal(9, 0xf0), Nal(1, 0x9a, 0x02)), ps, out var key2);
        Assert.False(key2);
        Assert.Equal([1], Types(delta!));
        // następna IDR BEZ SPS/PPS (koder ich nie powtarza) → z pamięci, przed obrazem
        var idr = H264AnnexB.Prepare(Au(Nal(9, 0xf0), Nal(5, 0x88, 0x81)), ps, out var key3);
        Assert.True(key3);
        Assert.Equal([7, 8, 5], Types(idr!));
        // dokładnie: SPS, PPS, IDR — każdy NAL z 4-bajtowym start code
        Assert.Equal(Au4(sps, pps, Nal(5, 0x88, 0x81)), idr);
    }

    static byte[] Au4(params byte[][] nals) => [.. nals.SelectMany(n => (byte[])[0, 0, 0, 1, .. n])];

    [Fact]
    public void NoweSpsZastepujeStare()
    {
        var ps = new H264Params();
        H264AnnexB.Prepare(Au(Nal(7, 1), Nal(8, 2), Nal(5, 3)), ps, out _);
        H264AnnexB.Prepare(Au(Nal(7, 9, 9), Nal(8, 8), Nal(5, 3)), ps, out _); // np. po zmianie rozmiaru okna
        Assert.Single(ps.Sps);
        Assert.Equal(Nal(7, 9, 9), ps.Sps[0]);
        Assert.Equal(Nal(8, 8), ps.Pps[0]);
    }

    [Fact]
    public void SameParametryBezObrazuNicNieWysylaja()
    {
        var ps = new H264Params();
        Assert.Null(H264AnnexB.Prepare(Au(Nal(7, 1), Nal(8, 2)), ps, out var key));
        Assert.False(key);
        Assert.True(ps.Ready); // ale zostają na następną IDR
        var idr = H264AnnexB.Prepare(Au(Nal(5, 3)), ps, out key);
        Assert.True(key);
        Assert.Equal([7, 8, 5], Types(idr!));
        Assert.Null(H264AnnexB.Prepare(Au(Nal(9, 0xf0), Nal(6, 1)), ps, out _));
    }

    [Fact]
    public void PierwszaIdrBezParametrowIdzieJakJest()
    {
        var ps = new H264Params();
        var idr = H264AnnexB.Prepare(Au(Nal(5, 3)), ps, out var key);
        Assert.True(key);
        Assert.Equal([5], Types(idr!));
    }

    [Fact]
    public void WyborDrogi()
    {
        Assert.Equal(new ScreenEncoderDecision(true, "auto"), ScreenEncoderChoice.Decide("auto", false, 0));
        Assert.Equal(new ScreenEncoderDecision(true, "auto"), ScreenEncoderChoice.Decide(null, false, 1));
        Assert.Equal(new ScreenEncoderDecision(false, "ustawienie"), ScreenEncoderChoice.Decide("cpu", false, 0));
        Assert.Equal(new ScreenEncoderDecision(false, "ustawienie"), ScreenEncoderChoice.Decide("cpu", true, 5));
        // gotowe H.264 + szyfrowanie w Livekit.Rtc.Dotnet 0.1.8 nie daje się odszyfrować → procesor
        Assert.Equal(new ScreenEncoderDecision(false, "szyfrowanie"), ScreenEncoderChoice.Decide("auto", true, 0));
        Assert.Equal(new ScreenEncoderDecision(false, "karta-zawiodla"), ScreenEncoderChoice.Decide("auto", false, ScreenEncoderChoice.MaxFailures));
        Assert.Equal("auto", ScreenEncoderChoice.Normalize("cokolwiek"));
        Assert.Equal("auto", ScreenEncoderChoice.Normalize(null));
        Assert.Equal("cpu", ScreenEncoderChoice.Normalize("cpu"));
        Assert.Equal("AMD", ScreenEncoderChoice.Vendor("VEN_1002"));
        Assert.Equal("NVIDIA", ScreenEncoderChoice.Vendor("ven_10de"));
        Assert.Equal("Intel", ScreenEncoderChoice.Vendor("VEN_8086"));
        Assert.Equal("", ScreenEncoderChoice.Vendor(null));
    }

    [Fact]
    public void ProsbyOKlatkeKluczowaNajwyzejCo300ms()
    {
        var r = new EncoderRate(8_000_000, 60);
        Assert.True(r.OnFeedback(true, null, null, 1000).Key);
        Assert.False(r.OnFeedback(true, null, null, 1100).Key);  // za wcześnie — czeka
        Assert.False(r.OnFeedback(false, null, null, 1200).Key);
        Assert.True(r.OnFeedback(false, null, null, 1300).Key);  // zaległa prośba po 300 ms
        Assert.False(r.OnFeedback(false, null, null, 2000).Key); // bez nowej prośby nic
        r.KeyProduced(2100);                                      // koder sam zrobił IDR (np. po zmianie rozmiaru)
        Assert.False(r.OnFeedback(true, null, null, 2200).Key);
        Assert.True(r.OnFeedback(false, null, null, 2400).Key);
        Assert.Equal(3, r.KeyRequests);
        Assert.Equal(3, r.KeysForced);
    }

    [Fact]
    public void PrzeplywnoscWGranicachIZProgiem()
    {
        var r = new EncoderRate(8_000_000, 60);
        Assert.Equal(EncoderRate.StartBps, r.Bitrate);              // start niżej niż maksimum
        Assert.Equal(3_000_000u, r.OnFeedback(false, 3_000_000, 60, 0).Bitrate);
        Assert.Null(r.OnFeedback(false, 3_100_000, 60, 10).Bitrate); // < 5% — bez przestawiania kodera
        Assert.Equal(8_000_000u, r.OnFeedback(false, 50_000_000, 60, 20).Bitrate); // ponad maksimum → maksimum
        Assert.Equal(EncoderRate.FloorBps, r.OnFeedback(false, 10_000, 60, 30).Bitrate); // łącze się sypie → najniżej 250 kb/s
        Assert.Null(r.OnFeedback(false, 0, null, 40).Bitrate);        // 0 = brak podpowiedzi
        Assert.Equal(10_000u, r.LastTargetBps);
        // czujnik cięcia: 720p → niższe maksimum, przepływność od razu w dół
        r.OnFeedback(false, 8_000_000, 60, 50);
        Assert.Equal(4_500_000u, r.SetLimits(4_500_000, 60));
        Assert.Equal(4_500_000u, r.Bitrate);
        Assert.Null(r.SetLimits(9_000_000, 60));
        // małe maksimum (np. 720p30 = 3 Mb/s): start = maksimum, nie wyżej
        Assert.Equal(1_000_000u, new EncoderRate(1_000_000, 30).Bitrate);
    }

    [Fact]
    public void MniejKlatekGdyLaczeTakChce()
    {
        var r = new EncoderRate(8_000_000, 60);
        // bez podpowiedzi albo z 60 kl/s — każda klatka (odstępy pilnuje okno)
        var n = 0; for (var t = 0; t < 1000; t += 16) if (r.Admit(t)) n++;
        Assert.Equal(63, n);
        r.OnFeedback(false, null, 30, 1000);
        n = 0; for (var t = 1000; t < 2000; t += 16) if (r.Admit(t)) n++;
        Assert.InRange(n, 28, 32);
        r.OnFeedback(false, null, 15, 2000);
        n = 0; for (var t = 2000; t < 3000; t += 16) if (r.Admit(t)) n++;
        Assert.InRange(n, 14, 17);
    }

    static readonly byte[] Idr = [0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xce, 0, 0, 0, 1, 0x65, 0x88];
    static readonly byte[] Delta = [0, 0, 0, 1, 0x41, 0x9a];

    [Fact]
    public void StraznikZdrowyKoder()
    {
        var w = new EncoderWatchdog();
        for (long t = 0; t < 10_000; t += 16) { w.Input(t); w.Output(t == 0 ? Idr : Delta, t + 5); Assert.Null(w.Check(t + 6)); }
        Assert.Equal(1, w.Keys);
        // nieruchomy ekran: brak klatek z ekranu przez 20 s to nie awaria
        Assert.Null(w.Check(30_000));
        // wymuszona IDR przychodzi z następną klatką
        w.KeyForced();
        Assert.Null(w.Check(40_000));
        w.Input(40_000); w.Output(Idr, 40_020);
        Assert.Null(w.Check(45_000));
        Assert.Equal(2, w.Keys);
    }

    [Fact]
    public void StraznikBrakRamekNaStarcieIWTrakcie()
    {
        var w = new EncoderWatchdog();
        for (long t = 1000; t < 4100; t += 16) w.Input(t);
        Assert.Null(w.Check(4000));
        Assert.Equal(EncoderWatchdog.NoOutputAtStart, w.Check(4017));
        var m = new EncoderWatchdog();
        m.Input(0); m.Output(Idr, 10);
        for (long t = 16; t < 5000; t += 16) m.Input(t);    // koder stanął w trakcie
        Assert.Equal(EncoderWatchdog.Stalled, m.Check(3100));
    }

    [Fact]
    public void StraznikKoderZOpoznieniemJednejKlatki()
    {
        // ramka wychodzi dopiero po następnej klatce; przy nieruchomym ekranie ostatnia czeka — to nie awaria
        var w = new EncoderWatchdog();
        w.Input(0);
        for (long t = 16; t < 1000; t += 16) { w.Input(t); w.Output(t == 16 ? Idr : Delta, t + 2); }
        Assert.Null(w.Check(20_000));
        w.Input(20_000); w.Output(Delta, 20_002);
        Assert.Null(w.Check(20_100));
    }

    [Fact]
    public void StraznikZawieszoneWywolanie()
    {
        var w = new EncoderWatchdog();
        w.Busy(true, 500);
        Assert.Null(w.Check(3400));
        Assert.Equal(EncoderWatchdog.Hung, w.Check(3501));
        w.Busy(false, 3600);
        Assert.Null(w.Check(3700));
    }

    [Fact]
    public void StraznikBezKlatkiKluczowej()
    {
        var w = new EncoderWatchdog();
        for (long t = 0; t < 2100; t += 16) { w.Input(t); w.Output(Delta, t + 5); } // ramki są, ale żadnej IDR
        Assert.Equal(EncoderWatchdog.NoKeyAtStart, w.Check(2100));
        var r = new EncoderWatchdog();
        r.Input(0); r.Output(Idr, 5);
        r.KeyForced();
        for (long t = 100; t < 2300; t += 16) { r.Input(t); r.Output(Delta, t + 5); } // koder nie słucha wymuszenia
        Assert.Null(r.Check(2000));
        Assert.Equal(EncoderWatchdog.NoKeyOnRequest, r.Check(2200));
        r.Restart(); // nowy koder (np. po zmianie rozmiaru) — liczy się od nowa
        Assert.Null(r.Check(2300));
    }

    [Fact]
    public void StraznikPusteRamki()
    {
        var w = new EncoderWatchdog();
        w.Input(0); w.Output(Idr, 5);
        w.Output([], 10); w.Output([1, 2, 3], 20);
        Assert.Null(w.Check(30));
        w.Output(Delta, 40); // dobra ramka zeruje licznik
        w.Output([], 50); w.Output([], 60); w.Output([0, 0, 0, 0], 70);
        Assert.Equal(EncoderWatchdog.Garbage, w.Check(80));
    }

    [Fact]
    public void PamiecAwariiDoNastepnejWersji()
    {
        Assert.Equal(0, GpuFailMemory.Count(5, "6.9.2", "6.10.0"));   // nowa wersja — nowa szansa
        Assert.Equal(2, GpuFailMemory.Count(2, "6.10.0", "6.10.0"));
        Assert.Equal((1, "6.10.0"), GpuFailMemory.Record(7, "6.9.2", "6.10.0"));
        var (n, v) = GpuFailMemory.Record(1, "6.10.0", "6.10.0");
        Assert.Equal(2, n);
        Assert.False(ScreenEncoderChoice.Decide("auto", false, GpuFailMemory.Count(n, v, "6.10.0")).Gpu);
        Assert.True(ScreenEncoderChoice.Decide("auto", false, GpuFailMemory.Count(n, v, "6.10.1")).Gpu);
    }

    [Fact]
    public void PrzeplywnoscTransmisjiTakaJakPrzed610()
    {
        Assert.Equal(8_000_000u, VoiceEngine.ScreenBitrate(1920, 1080, 60));
        Assert.Equal(6_000_000u, VoiceEngine.ScreenBitrate(1920, 1080, 30));
        Assert.Equal(12_000_000u, VoiceEngine.ScreenBitrate(2560, 1440, 60));
        Assert.Equal(4_500_000u, VoiceEngine.ScreenBitrate(1280, 720, 60));
        Assert.Equal(3_000_000u, VoiceEngine.ScreenBitrate(1280, 720, 30));
    }
}

/// <summary>
/// 6.10 na żywo z lokalnym LiveKit (GC_LK_URL — w CI livekit-server --dev): Jan nadaje GOTOWE H.264 (plik z testu, SPS/PPS tylko na początku,
/// jak u kodera, który ich nie powtarza), Ola ogląda od razu, Ewa dołącza później — dostaje obraz dzięki prośbie o klatkę kluczową i SPS/PPS
/// dokładanym przed IDR. Potem ta sama transmisja przechodzi na procesor (jak po awarii karty) i Ola dalej widzi obraz.
/// </summary>
public sealed class EncodedScreenTests
{
    static readonly string Url = Environment.GetEnvironmentVariable("GC_LK_URL") ?? "";
    static readonly string Key = Environment.GetEnvironmentVariable("GC_LK_KEY") ?? "devkey";
    static readonly string Secret = Environment.GetEnvironmentVariable("GC_LK_SECRET") ?? "secret";

    static string Token(string identity, string name, string room)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var head = B64(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = Key, ["sub"] = identity, ["name"] = name, ["nbf"] = now - 10, ["exp"] = now + 600,
            ["video"] = new Dictionary<string, object> { ["room"] = room, ["roomJoin"] = true, ["canPublish"] = true, ["canSubscribe"] = true, ["canPublishData"] = true, ["canPublishSources"] = new[] { "microphone", "camera", "screen_share", "screen_share_audio" } },
        }));
        return head + "." + body + "." + B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(head + "." + body)));
    }

    static VoiceMedia Media(long cid, string id, string name) => new(cid, Url, Token(id, name, $"vt-{cid}"), $"vt-{cid}", id);

    static async Task<bool> Until(Func<bool> ok, int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { if (ok()) return true; await Task.Delay(50); }
        return ok();
    }

    /// <summary>Ramki z pliku Annex-B (każda zaczyna się od AUD — tak zapisał je x264).</summary>
    static List<byte[]> Frames(string path)
    {
        var all = File.ReadAllBytes(path);
        var aud = H264AnnexB.Split(all).Where(n => n.Type == H264AnnexB.NalAud).Select(n => n.Start - 4).ToList();
        aud.Add(all.Length);
        return [.. aud.Zip(aud.Skip(1), (a, b) => all[Math.Max(0, a)..b])];
    }

    static long Decoded(VoiceEngine v, long uid, ref long seen)
    {
        var f = v.Feeds.FirstOrDefault(x => x.Screen && x.UserId == uid);
        return f is not null && f.TryCopy(ref seen, (_, _, _) => { }, 160, 90) ? 1 : 0;
    }

    [VoiceFact]
    public async Task GotoweH264DochodziDoWidzowIPrzechodziNaProcesor()
    {
        var frames = Frames(Path.Combine(AppContext.BaseDirectory, "Dane", "ekran-320x180.h264"));
        Assert.Equal(60, frames.Count);
        var cid = Random.Shared.NextInt64(100000, 999999);
        await using var jan = new VoiceEngine();
        await using var ola = new VoiceEngine();
        await using var ewa = new VoiceEngine();
        await jan.ConnectAsync(Media(cid, "31", "Jan"), 64, true, false);
        await ola.ConnectAsync(Media(cid, "32", "Ola"), 64, true, false);
        var sink = await jan.StartEncodedScreenShare(320, 180, 15, false);
        Assert.NotNull(sink);
        Assert.True(jan.ScreenSharing);
        ola.Watch(31);

        var ps = new H264Params();
        var rate = new EncoderRate(VoiceEngine.ScreenBitrate(320, 180, 15), 15);
        long keyReq = 0, forced = 0; ulong lastBps = 0; var i = 0;
        using var cts = new CancellationTokenSource();
        var t0 = Environment.TickCount64;
        // „koder”: kolejne ramki z pliku; prośba o klatkę kluczową = skok do najbliższej IDR (w aplikacji: CODECAPI_AVEncVideoForceKeyFrame)
        var feed = Task.Run(async () =>
        {
            long n = 0;
            while (!cts.IsCancellationRequested)
            {
                var now = Environment.TickCount64;
                var fb = sink!.TakeFeedback();
                if (fb.Key) keyReq++;
                if (fb.Bps is { } b) lastBps = b;
                if (rate.OnFeedback(fb.Key, fb.Bps, fb.Fps, now).Key)
                {
                    forced++;
                    while (!H264AnnexB.HasIdr(frames[i % frames.Count])) i++;
                }
                var data = H264AnnexB.Prepare(frames[i % frames.Count], ps, out var key);
                i++;
                if (data is not null) sink.Push(data, 320, 180, key, (now - t0) * 1000);
                n++;
                var due = t0 + n * 66 - Environment.TickCount64;
                if (due > 0) await Task.Delay((int)due);
            }
        });
        long seenO = 0, seenE = 0, gotO = 0, gotE = 0;
        var okO = await Until(() => (gotO += Decoded(ola, 31, ref seenO)) >= 15, 20000);
        // Ewa dołącza po kilku sekundach — pierwsza IDR z pliku już dawno minęła
        await ewa.ConnectAsync(Media(cid, "33", "Ewa"), 64, true, false);
        ewa.Watch(31);
        var okE = await Until(() => (gotE += Decoded(ewa, 31, ref seenE)) >= 10, 20000);
        var stats = await jan.ScreenStats();
        var sample = stats is null ? null : StreamProbe.Read(stats, true);

        // awaria karty w trakcie → ta sama transmisja dalej procesorem (nowa ścieżka obrazu)
        cts.Cancel();
        await feed;
        var push = await jan.ScreenToCpu(320, 180, 15);
        Assert.NotNull(push);
        Assert.True(sink!.Closed);
        Assert.False(sink.Push(frames[0], 320, 180, true, 0)); // stare ramki z karty już nie idą
        using var cts2 = new CancellationTokenSource();
        var cpu = Task.Run(async () =>
        {
            var px = new byte[320 * 180 * 4]; byte c = 0;
            while (!cts2.IsCancellationRequested) { Array.Fill(px, c++); push!(px, 320, 180); await Task.Delay(66); }
        });
        long seenC = 0, gotC = 0;
        var okC = await Until(() => (gotC += Decoded(ola, 31, ref seenC)) >= 10, 20000);
        var stats2 = await jan.ScreenStats();
        var sample2 = stats2 is null ? null : StreamProbe.Read(stats2, true);
        cts2.Cancel();
        await cpu;
        await jan.StopScreenShare();
        Assert.False(jan.ScreenSharing);

        Assert.True(okO, $"Ola nie widzi gotowego H.264 (klatek: {gotO}, przyjętych: {sink.Accepted}, odrzuconych: {sink.Dropped})");
        Assert.True(okE, $"Ewa (później) nie widzi obrazu (klatek: {gotE}, prośby o klatkę kluczową: {keyReq})");
        Assert.True(keyReq > 0, "brak próśb o klatkę kluczową od LiveKit");
        Assert.True(forced > 0, "prośba o klatkę kluczową nie dotarła do „kodera”");
        Assert.True(lastBps > 0, "brak docelowej przepływności z oceny łącza");
        Assert.True(sink.Keyframes > 1, "klatki kluczowe nie poszły");
        Assert.Equal("LiveKit pre-encoded passthrough", sample?.Impl);
        Assert.True(okC, $"po przejściu na procesor Ola nie widzi obrazu (klatek: {gotC})");
        Assert.NotEqual("LiveKit pre-encoded passthrough", sample2?.Impl);
    }

    /// <summary>Rozmowa szyfrowana: gotowe H.264 odmówione (biblioteka 0.1.8 — widzowie by go nie odszyfrowali), okno wraca do procesora.</summary>
    [VoiceFact]
    public async Task SzyfrowanaRozmowaBezGotowegoH264()
    {
        var cid = Random.Shared.NextInt64(100000, 999999);
        await using var jan = new VoiceEngine();
        var key = new GibCord.Core.E2ee.E2eeKey(GibCord.Core.E2ee.E2eeCrypto.NewCallKey(), 0);
        await jan.ConnectAsync(Media(cid, "41", "Jan") with { E2ee = true }, 64, true, false, default, key);
        Assert.True(jan.Encrypted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => jan.StartEncodedScreenShare(320, 180, 15, false));
        Assert.False(jan.ScreenSharing);
        Assert.NotNull(await jan.StartScreenShare(320, 180, 15, false));
        Assert.True(jan.ScreenSharing);
    }
}
