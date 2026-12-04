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
        Assert.Equal(new ScreenEncoderDecision(true, "auto"), ScreenEncoderChoice.Decide("auto", 0));
        Assert.Equal(new ScreenEncoderDecision(true, "auto"), ScreenEncoderChoice.Decide(null, 1));
        Assert.Equal(new ScreenEncoderDecision(false, "ustawienie"), ScreenEncoderChoice.Decide("cpu", 0));
        Assert.Equal(new ScreenEncoderDecision(false, "ustawienie"), ScreenEncoderChoice.Decide("cpu", 5));
        // rozmowy szyfrowane też kartą (ramki po H264AnnexB.Prepare odszyfrowują się u widzów) — szyfrowanie nie jest już powodem
        Assert.Equal(new ScreenEncoderDecision(false, "karta-zawiodla"), ScreenEncoderChoice.Decide("auto", ScreenEncoderChoice.MaxFailures));
        Assert.Equal("auto", ScreenEncoderChoice.Normalize("cokolwiek"));
        Assert.Equal("auto", ScreenEncoderChoice.Normalize(null));
        Assert.Equal("cpu", ScreenEncoderChoice.Normalize("cpu"));
        Assert.Equal("AMD", ScreenEncoderChoice.Vendor("VEN_1002"));
        Assert.Equal("NVIDIA", ScreenEncoderChoice.Vendor("ven_10de"));
        Assert.Equal("Intel", ScreenEncoderChoice.Vendor("VEN_8086"));
        Assert.Equal("", ScreenEncoderChoice.Vendor(null));
    }

    // ───────── 6.10: przeróbka ramek pod szyfrowanie LiveKit (badanie-gpu/e2ee/WYNIK.md) ─────────

    static readonly byte[] Pps264Baseline = [0x68, 0xce, 0x38, 0x80]; // x264 Baseline: entropy_coding_mode_flag = 0 (CAVLC)
    static readonly byte[] Pps264High = [0x68, 0xee, 0x3c, 0x80];     // typowe High: CABAC

    /// <summary>Prawdziwa pierwsza ramka z próby E2EE (x264 720p Baseline): AUD, SPS, PPS, długie SEI i 6 plastrów IDR z 3-bajtowymi kodami startu.</summary>
    static byte[] RealIdr() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Dane", "idr-720p-x264.h264"));

    /// <summary>Długości kodów startu w kolejności NAL-i (3 albo 4).</summary>
    static List<int> StartCodes(byte[] d)
    {
        var r = new List<int>();
        for (var i = 0; i + 2 < d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) { r.Add(i > 0 && d[i - 1] == 0 ? 4 : 3); i += 2; }
        return r;
    }

    static List<bool> Bits(ReadOnlySpan<byte> rbsp)
    {
        var b = new List<bool>(rbsp.Length * 8);
        foreach (var x in rbsp) for (var k = 7; k >= 0; k--) b.Add(((x >> k) & 1) == 1);
        while (b.Count > 0 && !b[^1]) b.RemoveAt(b.Count - 1); // do bitu stopu włącznie
        return b;
    }

    [Fact]
    public void PrawdziwaRamkaX264MaKrotkieKodyStartuIDlugieSei()
    {
        var au = RealIdr();
        var nals = H264AnnexB.Split(au);
        Assert.Equal([9, 7, 8, 6, 5, 5, 5, 5, 5, 5], nals.Select(n => n.Type));
        Assert.Contains(3, StartCodes(au));                          // tego nie odszyfruje żaden widz
        Assert.True(nals.First(n => n.Type == 5).Start > 255);       // SEI przekręca 8-bitowy licznik jawnych bajtów
        Assert.Equal(0x88, au[nals.First(n => n.Type == 5).Start + 1]); // slice_type 7
    }

    [Fact]
    public void PrzerobkaPodSzyfrowanieNaPrawdziwejRamce()
    {
        var au = RealIdr();
        var src = H264AnnexB.Split(au);
        var ps = new H264Params();
        var o = H264AnnexB.Prepare(au, ps, out var key, out var clear)!;
        Assert.True(key);
        Assert.True(ps.Cavlc);
        var nals = H264AnnexB.Split(o);
        // (2) bez AUD i SEI; SPS i PPS przed plastrami
        Assert.Equal([7, 8, 5, 5, 5, 5, 5, 5], nals.Select(n => n.Type));
        // (1) każdy kod startu 4-bajtowy
        Assert.All(StartCodes(o), l => Assert.Equal(4, l));
        Assert.Equal(nals.Count, StartCodes(o).Count);
        // jawny początek krótki (SPS + PPS), daleko od granicy 255
        Assert.Equal(nals[2].Start + 2, clear);
        Assert.InRange(clear, 10, 80);
        // (3) pierwszy plaster: first_mb = 0, slice_type 7 → 2, pps_id = 0 już w jawnym bajcie; reszta bitów ta sama
        var before = H264AnnexB.Unescape(au.AsSpan(src[4].Start + 1, src[4].Length - 1));
        var after = H264AnnexB.Unescape(o.AsSpan(nals[2].Start + 1, nals[2].Length - 1));
        Assert.Equal(0xB8, o[nals[2].Start + 1]);
        Assert.Equal(au[src[4].Start], o[nals[2].Start]); // nagłówek NAL bez zmian
        int bit = 0;
        Assert.Equal(0u, H264AnnexB.Ue(after, ref bit));   // first_mb_in_slice
        Assert.Equal(2u, H264AnnexB.Ue(after, ref bit));   // slice_type
        Assert.Equal(0u, H264AnnexB.Ue(after, ref bit));   // pic_parameter_set_id
        Assert.True(bit <= 8, "pps_id musi się kończyć w pierwszym bajcie plastra (jawnym)");
        var bb = Bits(before); var ba = Bits(after);
        Assert.Equal(bb.Count - 4, ba.Count);
        Assert.Equal(bb.Skip(8), ba.Skip(4));
        // pozostałe plastry (first_mb ≠ 0) bez zmian, bajt w bajt
        for (var i = 3; i < nals.Count; i++)
            Assert.Equal(au.AsSpan(src[i + 2].Start, src[i + 2].Length).ToArray(), o.AsSpan(nals[i].Start, nals[i].Length).ToArray());
    }

    [Fact]
    public void PrzepisanieSliceTypeTylkoGdyTrzeba()
    {
        Assert.True(H264AnnexB.PpsCavlc(Pps264Baseline));
        Assert.False(H264AnnexB.PpsCavlc(Pps264High));
        Assert.Null(H264AnnexB.PpsCavlc([0x68]));
        // plaster P (slice_type 5) i plaster I od makrobloku > 0 — bez zmian
        Assert.Null(H264AnnexB.SliceType7To2([0x41, 0x9a, 0x02, 0x80]));
        Assert.Null(H264AnnexB.SliceType7To2([0x65, 0x00, 0x50, 0x80]));
        Assert.Null(H264AnnexB.SliceType7To2([0x67, 0x88, 0x84, 0x80])); // to nie plaster
        // CABAC (PPS High): bity plastra są wyrównane do bajtu — nie wolno przesuwać
        var ps = new H264Params();
        var idr = Au([0x67, 0x64, 0x00, 0x1f], Pps264High, [0x65, 0x88, 0x84, 0x00, 0x21, 0x80]);
        var o = H264AnnexB.Prepare(idr, ps, out _)!;
        Assert.False(ps.Cavlc);
        Assert.Equal(0x88, o[H264AnnexB.Split(o)[2].Start + 1]);
        // CAVLC: przepisane, także plaster I w ramce bez IDR (NAL 1)
        ps = new H264Params();
        H264AnnexB.Prepare(Au([0x67, 0x42, 0xc0, 0x1f], Pps264Baseline, [0x65, 0x88, 0x84, 0x21, 0x80]), ps, out _);
        var intra = H264AnnexB.Prepare(Au([0x41, 0x88, 0x84, 0x21, 0x80]), ps, out var key)!;
        Assert.False(key);
        Assert.Equal(0xB8, intra[5]);
    }

    [Fact]
    public void OchronaPrzedUdawanymKodemStartuPoPrzesunieciu()
    {
        // po przesunięciu o 4 bity powstają bajty 00 00 0x — muszą dostać bajt 03, a odczyt (Unescape) daje te same bity
        byte[] nal = [0x65, 0x88, 0x80, 0x00, 0x00, 0x03, 0x01, 0x00, 0x00, 0x03, 0x00, 0x10, 0x80];
        var o = H264AnnexB.SliceType7To2(nal)!;
        for (var i = 3; i < o.Length; i++) Assert.False(o[i - 3] == 0 && o[i - 2] == 0 && o[i - 1] <= 2 && i - 1 > 0, $"udawany kod startu na {i - 3}");
        var b0 = Bits(H264AnnexB.Unescape(nal.AsSpan(1))); var b1 = Bits(H264AnnexB.Unescape(o.AsSpan(1)));
        Assert.Equal(b0.Skip(8), b1.Skip(4));
        Assert.Equal(H264AnnexB.Escape(H264AnnexB.Unescape(nal.AsSpan(1))), nal[1..]);
    }

    /// <summary>Do sprawdzenia ręcznego (ffmpeg -f framemd5): GC_H264_DUMP_SRC=plik.h264 GC_H264_DUMP=wynik.h264 — cały plik po przeróbce.</summary>
    [Fact]
    public void ZrzutPrzerobionegoStrumienia()
    {
        var srcPath = Environment.GetEnvironmentVariable("GC_H264_DUMP_SRC"); var dst = Environment.GetEnvironmentVariable("GC_H264_DUMP");
        if (string.IsNullOrEmpty(srcPath) || string.IsNullOrEmpty(dst)) return;
        var all = File.ReadAllBytes(srcPath);
        var aud = H264AnnexB.Split(all).Where(n => n.Type == H264AnnexB.NalAud).Select(n => n.Start - 4).ToList();
        aud.Add(all.Length);
        var ps = new H264Params();
        using var f = File.Create(dst);
        foreach (var (a, b) in aud.Zip(aud.Skip(1))) if (H264AnnexB.Prepare(all.AsSpan(Math.Max(0, a), b - Math.Max(0, a)), ps, out _) is { } o) f.Write(o);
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
        Assert.False(ScreenEncoderChoice.Decide("auto", GpuFailMemory.Count(n, v, "6.10.0")).Gpu);
        Assert.True(ScreenEncoderChoice.Decide("auto", GpuFailMemory.Count(n, v, "6.10.1")).Gpu);
    }

    [Fact]
    public void SprawdzenieWysylaniaGotowegoH264()
    {
        var c = new EncodedSendCheck();
        // zdrowo: przybywa zakodowanych ramek
        for (long t = 0, p = 0, e = 0; t < 10_000; t += 1000, p += 15, e += 15) Assert.Null(c.Add(t, p, "h264", e));
        // inny kodek niż H.264 (raz w CI: „frame codec does not match sender codec”) — od razu
        Assert.Equal("zly-kodek:vp8", new EncodedSendCheck().Add(0, 0, "vp8", 0));
        // nowa ścieżka: podajemy ramki, a żadna nie zakodowana przez 6 s (czas na połączenie) → nie wysyła
        var d = new EncodedSendCheck();
        Assert.Null(d.Add(0, 0, null, 0));
        Assert.Null(d.Add(3000, 45, "h264", 0));
        Assert.Null(d.Add(5000, 75, "h264", 0));
        Assert.Equal(EncodedSendCheck.NotSending, d.Add(6000, 90, "h264", 0));
        // wysyłała, potem przestała: 3 s
        var e2 = new EncodedSendCheck();
        Assert.Null(e2.Add(0, 0, "h264", 0));
        Assert.Null(e2.Add(1000, 15, "h264", 10));
        Assert.Null(e2.Add(3000, 45, "h264", 10));
        Assert.Equal(EncodedSendCheck.NotSending, e2.Add(4000, 60, "h264", 10));
        // nieruchomy ekran: nic nie podajemy — to nie błąd
        var s = new EncodedSendCheck();
        Assert.Null(s.Add(0, 100, "h264", 90));
        Assert.Null(s.Add(10_000, 100, "h264", 90));
        // po nowej publikacji liczniki od zera
        s.Reset();
        Assert.Null(s.Add(11_000, 0, "h264", 0));
    }

    [Fact]
    public void ZaplanowaneKlatkiKluczowe()
    {
        var k = new KeyframeSchedule(1000);
        Assert.False(k.Due(1500));
        Assert.True(k.Due(2000));   // 1 s po publikacji
        Assert.False(k.Due(2100));
        Assert.True(k.Due(3600));   // 2,5 s po publikacji
        Assert.False(k.Due(10_000));
        k.NewViewer(20_000);        // nowy widz: od razu i po 1,5 s
        Assert.True(k.Due(20_000));
        Assert.False(k.Due(21_000));
        Assert.True(k.Due(21_500));
        Assert.False(k.Due(30_000));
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

        var fe = new FileEncoder(jan, sink!, frames, "GotoweH264");
        fe.Start();
        long seenO = 0, seenE = 0, gotO = 0, gotE = 0;
        var okO = await Until(() => (gotO += Decoded(ola, 31, ref seenO)) >= 15, 20000);
        var diagO = await jan.ScreenSendDiag(); // stan nadawcy w chwili, gdy Ola już powinna widzieć obraz
        // Ewa dołącza po kilku sekundach — pierwsza IDR z pliku już dawno minęła
        await ewa.ConnectAsync(Media(cid, "33", "Ewa"), 64, true, false);
        ewa.Watch(31);
        var okE = await Until(() => (gotE += Decoded(ewa, 31, ref seenE)) >= 10, 20000);
        var stats = await jan.ScreenStats();
        var sample = stats is null ? null : StreamProbe.Read(stats, true);

        // awaria karty w trakcie → ta sama transmisja dalej procesorem (nowa ścieżka obrazu)
        await fe.StopAsync();
        var last = fe.Sink;
        var push = await jan.ScreenToCpu(320, 180, 15);
        Assert.NotNull(push);
        Assert.True(last.Closed);
        Assert.False(last.Push(frames[0], 320, 180, true, 0)); // stare ramki z karty już nie idą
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

        fe.Log($"Ola {gotO}, Ewa {gotE}, prośby o IDR {fe.KeyRequests}, wymuszone {fe.Forced}, IDR wysłane {fe.KeysSent}, publikacje od nowa {fe.Republished}, odnowienia u Oli {ola.ScreenRetries(31)}, u Ewy {ewa.ScreenRetries(31)}");
        Assert.True(okO, $"Ola nie widzi gotowego H.264 (klatek: {gotO}, przyjętych: {last.Accepted}, odrzuconych: {last.Dropped}, publikacje od nowa: {fe.Republished}; nadawca: {diagO})");
        Assert.True(okE, $"Ewa (później) nie widzi obrazu (klatek: {gotE}, prośby o klatkę kluczową: {fe.KeyRequests})");
        Assert.True(fe.KeyRequests > 0, "brak próśb o klatkę kluczową od LiveKit");
        Assert.True(fe.Forced > 0, "prośba o klatkę kluczową nie dotarła do „kodera”");
        Assert.True(fe.LastBps > 0, "brak docelowej przepływności z oceny łącza");
        Assert.True(fe.KeysSent > 1, "klatki kluczowe nie poszły");
        Assert.Equal("LiveKit pre-encoded passthrough", sample?.Impl);
        Assert.True(okC, $"po przejściu na procesor Ola nie widzi obrazu (klatek: {gotC})");
        Assert.NotEqual("LiveKit pre-encoded passthrough", sample2?.Impl);
    }

    /// <summary>
    /// 6.10.1: ścieżka gotowego H.264, której LiveKit nie wysyła (każda ramka odrzucona — jak w CI 4.12, gdy ścieżka dostała inny kodek):
    /// sprawdzenie statystyk nadawcy to wykrywa w ~3 s i publikuje ścieżkę od nowa — Ola widzi obraz bez niczyjej pomocy.
    /// </summary>
    [VoiceFact]
    public async Task NiewysylanaSciezkaPublikujeSieOdNowa()
    {
        var frames = Frames(Path.Combine(AppContext.BaseDirectory, "Dane", "ekran-320x180.h264"));
        var cid = Random.Shared.NextInt64(100000, 999999);
        await using var jan = new VoiceEngine();
        await using var ola = new VoiceEngine();
        await jan.ConnectAsync(Media(cid, "51", "Jan"), 64, true, false);
        await ola.ConnectAsync(Media(cid, "52", "Ola"), 64, true, false);
        var sink = await jan.StartEncodedScreenShare(320, 180, 15, false);
        sink!.SimulateWrongCodec = true;
        ola.Watch(51);
        var fe = new FileEncoder(jan, sink, frames, "Niewysylana");
        fe.Start();
        long seen = 0, got = 0;
        var ok = await Until(() => (got += Decoded(ola, 51, ref seen)) >= 15, 25000);
        var diag = await jan.ScreenSendDiag();
        await fe.StopAsync();
        fe.Log($"Ola {got}, publikacje od nowa {fe.Republished}, nadawca: {diag}");
        Assert.True(fe.Republished >= 1, "nie wykryto, że LiveKit nie wysyła obrazu");
        Assert.True(ok, $"po publikacji od nowa Ola dalej nie widzi obrazu ({got} klatek; {diag})");
        Assert.Equal("h264", (await jan.ScreenStats()) is { } st ? StreamProbe.Read(st, true)?.Codec : null);
    }

    /// <summary>
    /// 6.10.1: widz oglądający transmisję, z której przez 4 s nie przyszła żadna klatka, subskrybuje ją od nowa (serwer prosi nadawcę
    /// o klatkę kluczową) — i dalej normalnie ogląda, gdy obraz popłynie.
    /// </summary>
    [VoiceFact]
    public async Task WidzBezObrazuSubskrybujeOdNowa()
    {
        var frames = Frames(Path.Combine(AppContext.BaseDirectory, "Dane", "ekran-320x180.h264"));
        var cid = Random.Shared.NextInt64(100000, 999999);
        await using var jan = new VoiceEngine();
        await using var ola = new VoiceEngine();
        await jan.ConnectAsync(Media(cid, "61", "Jan"), 64, true, false);
        await ola.ConnectAsync(Media(cid, "62", "Ola"), 64, true, false);
        var sink = await jan.StartEncodedScreenShare(320, 180, 15, false);
        ola.Watch(61);
        var retried = await Until(() => ola.ScreenRetries(61) >= 1, 12000); // nadawca jeszcze nic nie wysyła
        var fe = new FileEncoder(jan, sink!, frames, "WidzBezObrazu");
        fe.Start();
        long seen = 0, got = 0;
        var ok = await Until(() => (got += Decoded(ola, 61, ref seen)) >= 15, 20000);
        await fe.StopAsync();
        fe.Log($"odnowienia u Oli {ola.ScreenRetries(61)}, potem {got} klatek");
        Assert.True(retried, "widz nie ponowił subskrypcji mimo braku obrazu");
        Assert.True(ok, $"po ponownej subskrypcji Ola nie widzi obrazu ({got} klatek)");
        Assert.InRange(ola.ScreenRetries(61), 1, VoiceEngine.MaxScreenRetries);
    }

    /// <summary>
    /// 6.10: rozmowa szyfrowana (E2EE) z GOTOWYM H.264. Plik z x264 ma 3-bajtowe kody startu, SEI i slice_type 7 — bez przeróbki
    /// (H264AnnexB.Prepare) żaden widz by go nie odszyfrował. Ola i Ania (spóźniona — klatka kluczowa po prośbie) mają klucz rozmowy
    /// i widzą obraz, Kuba ma inny klucz i nie widzi nic. Szyfruje sam LiveKit (ścieżka jest GCM), my tylko przerabiamy ramki.
    /// </summary>
    [VoiceFact]
    public async Task SzyfrowanaRozmowaGotoweH264()
    {
        var frames = Frames(Path.Combine(AppContext.BaseDirectory, "Dane", "ekran-320x180.h264"));
        var cid = Random.Shared.NextInt64(100000, 999999);
        var key = new GibCord.Core.E2ee.E2eeKey(GibCord.Core.E2ee.E2eeCrypto.NewCallKey(), 0);
        var wrong = new GibCord.Core.E2ee.E2eeKey(GibCord.Core.E2ee.E2eeCrypto.NewCallKey(), 0);
        await using var jan = new VoiceEngine();
        await using var ola = new VoiceEngine();
        await using var ania = new VoiceEngine();
        await using var kuba = new VoiceEngine();
        await jan.ConnectAsync(Media(cid, "41", "Jan") with { E2ee = true }, 64, true, false, default, key);
        await ola.ConnectAsync(Media(cid, "42", "Ola") with { E2ee = true }, 64, true, false, default, key);
        await kuba.ConnectAsync(Media(cid, "43", "Kuba") with { E2ee = true }, 64, true, false, default, wrong);
        Assert.True(jan.Encrypted && ola.Encrypted && kuba.Encrypted);
        var sink = await jan.StartEncodedScreenShare(320, 180, 15, false);
        Assert.NotNull(sink);
        ola.Watch(41); kuba.Watch(41);
        var fe = new FileEncoder(jan, sink!, frames, "SzyfrowanaGotoweH264");
        fe.Start();
        long seenO = 0, gotO = 0, seenA = 0, gotA = 0, seenK = 0, gotK = 0;
        var okO = await Until(() => (gotO += Decoded(ola, 41, ref seenO)) >= 15, 20000);
        await ania.ConnectAsync(Media(cid, "44", "Ania") with { E2ee = true }, 64, true, false, default, key);
        ania.Watch(41);
        var okA = await Until(() => (gotA += Decoded(ania, 41, ref seenA)) >= 10, 20000);
        await Until(() => (gotK += Decoded(kuba, 41, ref seenK)) > 0, 3000); // Kuba (zły klucz) przez ten czas nic
        var dbg = $"\nJan: {jan.E2eeDebug()}\nOla: {ola.E2eeDebug()}\nKuba: {kuba.E2eeDebug()}\nnadawca: {await jan.ScreenSendDiag()}";
        await fe.StopAsync();
        await jan.StopScreenShare();
        fe.Log($"Ola {gotO}, Ania {gotA}, Kuba (zły klucz) {gotK}, prośby o IDR {fe.KeyRequests}, IDR wysłane {fe.KeysSent}, publikacje od nowa {fe.Republished}");
        Assert.True(okO, $"Ola (dobry klucz) nie widzi szyfrowanego gotowego H.264: {gotO} klatek, przyjętych {fe.Sink.Accepted}, publikacje od nowa {fe.Republished}, stan {ola.CryptStateOf(41)}{dbg}");
        Assert.True(okA, $"Ania (później, dobry klucz) nie widzi obrazu: {gotA} klatek, prośby o IDR {fe.KeyRequests}, stan {ania.CryptStateOf(41)}{dbg}");
        Assert.Equal(0, gotK);
        Assert.NotEqual(LiveKit.Proto.EncryptionState.Ok, kuba.CryptStateOf(41));
        Assert.InRange(fe.MaxClear, 1, 255);
    }
}

/// <summary>
/// 6.10.1: „koder” z pliku zachowujący się jak ScreenShare w aplikacji: ramka co 66 ms, klatka kluczowa na prośbę LiveKit albo z planu
/// (skok do najbliższej IDR), co 1 s sprawdzenie, czy LiveKit naprawdę wysyła (statystyki nadawcy) — jeśli nie, publikacja od nowa.
/// Zdarzenia trafiają do pliku <see cref="LogPath"/> (CI wypisuje go po pętli prób).
/// </summary>
sealed class FileEncoder
{
    public static string LogPath => Path.Combine(Path.GetTempPath(), "gc-transmisja-zdarzenia.txt");
    readonly VoiceEngine _v;
    readonly List<byte[]> _frames;
    readonly string _name;
    readonly CancellationTokenSource _cts = new();
    Task? _task;
    public EncodedScreen Sink { get; }
    public long KeyRequests, Forced, KeysSent, MaxClear;
    /// <summary>Publikacje od nowa: tuż po publikacji (zły kodek — VoiceEngine sam) i po sprawdzeniu wysyłania (tutaj).</summary>
    public int Republished => Sink.Republished;
    public ulong LastBps;

    public FileEncoder(VoiceEngine v, EncodedScreen sink, List<byte[]> frames, string name)
    {
        _v = v; Sink = sink; _frames = frames; _name = name;
        v.Note += m => Log("VoiceEngine: " + m); // np. „ścieżka … wynegocjowana jako vp8 — publikacja od nowa”
    }

    public void Log(string m) { try { File.AppendAllText(LogPath, $"{DateTime.UtcNow:HH:mm:ss.fff} {_name}: {m}\n"); } catch { } }

    public void Start() => _task = Task.Run(Run);

    async Task Run()
    {
        var ps = new H264Params();
        var rate = new EncoderRate(VoiceEngine.ScreenBitrate(320, 180, 15), 15);
        var t0 = Environment.TickCount64; long n = 0, check = t0; var i = 0;
        while (!_cts.IsCancellationRequested)
        {
            var now = Environment.TickCount64;
            var fb = Sink.TakeFeedback();
            if (fb.Key) KeyRequests++;
            if (fb.Bps is { } b) LastBps = b;
            if (rate.OnFeedback(fb.Key, fb.Bps, fb.Fps, now).Key) { Forced++; while (!H264AnnexB.HasIdr(_frames[i % _frames.Count])) i++; }
            var data = H264AnnexB.Prepare(_frames[i % _frames.Count], ps, out var key, out var clear);
            i++;
            if (data is not null && Sink.Push(data, 320, 180, key, (now - t0) * 1000)) { if (key) KeysSent++; MaxClear = Math.Max(MaxClear, clear); }
            if (now - check >= 1000)
            {
                check = now;
                if (await _v.CheckEncodedScreen() is { } why)
                {
                    Log($"LiveKit nie wysyła ({why}; {await _v.ScreenSendDiag()}) — publikacja od nowa");
                    if (Sink.Republished < 3 && await _v.RepublishEncodedScreen()) { while (!H264AnnexB.HasIdr(_frames[i % _frames.Count])) i++; }
                }
            }
            n++;
            var due = t0 + n * 66 - Environment.TickCount64;
            if (due > 0) await Task.Delay((int)due);
        }
    }

    public async Task StopAsync() { _cts.Cancel(); if (_task is not null) await _task; }
}
