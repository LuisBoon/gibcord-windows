using System.Diagnostics;
using System.Text.Json;
using GibCord.Core.Voice;
using Xunit.Abstractions;

namespace GibCord.Core.Tests;

/// <summary>
/// Test z biblioteką RNNoise: pomijany, gdy jej nie ma (np. Linux bez native/rnnoise/buduj-rnnoise.sh),
/// ale w CI (GC_RNNOISE=1) brak biblioteki to błąd — rnnoise.dll musi dojść do testów, aplikacji i paczki Sklepu.
/// </summary>
public sealed class RnnoiseFactAttribute : FactAttribute
{
    public RnnoiseFactAttribute()
    {
        if (!Rnnoise.Available && Environment.GetEnvironmentVariable("GC_RNNOISE") != "1")
            Skip = "Brak biblioteki RNNoise (" + Rnnoise.LoadError + ")";
    }
}

/// <summary>6.8: tłumienie szumów — tryby jak na stronie, migracja starego ustawienia, szybki przycisk, bramka VAD i RNNoise.</summary>
public sealed class NoiseTests(ITestOutputHelper log)
{
    const int Rate = 48000;

    [Fact]
    public void TrybyIMigracjaStaregoUstawienia()
    {
        // nowe ustawienia: od 6.9.2 domyślnie bez tłumienia i bez usuwania echa (prośba właściciela)
        Assert.Equal("off", new VoiceOptions().NoiseChoice);
        Assert.False(new VoiceOptions().EchoCancellation);
        // ustawienia sprzed 6.8 (sam przełącznik „Redukcja szumów”): włączony → „AI”, wyłączony → „Wyłączona”
        var on = JsonSerializer.Deserialize<VoiceOptions>("{\"noiseSuppression\":true,\"echoCancellation\":true}", Json.Options)!;
        var off = JsonSerializer.Deserialize<VoiceOptions>("{\"noiseSuppression\":false}", Json.Options)!;
        Assert.Null(on.NoiseMode);
        Assert.Equal("ai", on.NoiseChoice);
        Assert.Equal("off", off.NoiseChoice);
        Assert.Equal("off", off.NoiseEff);
        // wybór trybu zapisuje się i trzyma stare pole w zgodzie (starsza wersja po cofnięciu dalej tłumi)
        var o = new VoiceOptions { NoiseMode = "max" };
        var back = JsonSerializer.Deserialize<VoiceOptions>(JsonSerializer.Serialize(o, Json.Options), Json.Options)!;
        Assert.Equal("max", back.NoiseMode);
        Assert.Equal("max", back.NoiseLastAi);
        Assert.True(back.NoiseSuppression);
        Assert.DoesNotContain("noiseEff", JsonSerializer.Serialize(o, Json.Options)); // tryb faktyczny nie trafia do pliku
        o.NoiseMode = "off";
        Assert.False(o.NoiseSuppression);
        o.NoiseMode = "dziwny"; // nieznana wartość = jak brak wyboru
        Assert.Null(o.NoiseMode);
        // bez biblioteki RNNoise tryby AI działają jak „Zwykła” (filtr WebRTC), z biblioteką — naprawdę AI
        var ai = new VoiceOptions { NoiseMode = "ai" };
        Assert.Equal(Rnnoise.Available ? "ai" : "browser", ai.NoiseEff);
        Assert.Equal(Rnnoise.Available, ai.NoiseAiOn);
        Assert.Equal("browser", new VoiceOptions { NoiseMode = "browser" }.NoiseEff);
        Assert.Equal("AI Max", VoiceOptions.NoiseName("max"));
        Assert.Equal("Wyłączona", VoiceOptions.NoiseName("off"));
    }

    [Fact]
    public void SzybkiPrzyciskWracaDoOstatniegoTrybuAi()
    {
        var o = new VoiceOptions { NoiseMode = "ai" }; // ktoś z włączonym „AI”
        Assert.Equal("browser", o.ToggleAiNoise());
        Assert.Equal("ai", o.ToggleAiNoise()); // domyślnie wraca „AI”
        o.NoiseMode = "max";                    // wybór w ustawieniach głosu
        Assert.Equal("browser", o.ToggleAiNoise());
        Assert.Equal("max", o.ToggleAiNoise()); // ostatni tryb AI
        o.NoiseMode = "off";
        Assert.Equal("max", o.ToggleAiNoise()); // z „Wyłączona” też do AI
        var fresh = new VoiceOptions { NoiseMode = "off" };
        Assert.Equal("ai", fresh.ToggleAiNoise());
    }

    static short[] Const(short v) { var f = new short[480]; Array.Fill(f, v); return f; }
    static double Gain(short[] f, short v) => f.Average(x => (double)x) / v;

    [Fact]
    public void BramkaVadSciszaPrzerwyIOtwieraSieNaMowe()
    {
        const short A = 10000;
        var g = new VadGate("ai");
        // przerwa (VAD bliski 0): ściszenie do −24 dB
        for (var i = 0; i < 10; i++) g.Apply(Const(A), 0.02f);
        var f = Const(A); Assert.False(g.Apply(f, 0.02f));
        Assert.InRange(20 * Math.Log10(Gain(f, A)), -25, -23);
        // pojedynczy klik klawiatury (jedna ramka z wysokim VAD) nie otwiera bramki
        Assert.False(g.Apply(Const(A), 1f));
        Assert.False(g.Apply(Const(A), 0.05f));
        // mowa: otwarcie po ~2 ramkach, po ~2 ms pełna głośność
        for (var i = 0; i < 3; i++) g.Apply(Const(A), 0.95f);
        f = Const(A); Assert.True(g.Apply(f, 0.95f));
        Assert.Equal(A, f[^1]);
        // koniec zdania: bramka trzyma (350 ms), potem łagodnie ścisza
        for (var i = 0; i < 30; i++) Assert.True(g.Apply(Const(A), 0.05f));
        for (var i = 0; i < 40; i++) g.Apply(Const(A), 0.05f);
        f = Const(A); g.Apply(f, 0.05f);
        Assert.InRange(20 * Math.Log10(Gain(f, A)), -25, -23);
        // AI Max: wyższy próg i −50 dB w przerwach
        var m = new VadGate("max");
        for (var i = 0; i < 10; i++) m.Apply(Const(A), 0.55f); // 0,55 otwiera „AI”, ale nie „AI Max”
        f = Const(A); Assert.False(m.Apply(f, 0.55f));
        Assert.InRange(20 * Math.Log10(Math.Max(1e-6, Gain(f, A))), -60, -45);
        Assert.Equal("max", m.Mode);
    }

    // ── RNNoise na próbce: mowa (LibriVox, domena publiczna; 3,2 s, 16 kHz) + szum wentylatora ──

    /// <summary>Szum „wentylator”: różowy + brązowy, deterministyczny (ten sam w każdym przebiegu), RMS 1.</summary>
    static float[] Fan(int n)
    {
        uint seed = 12345;
        double Rnd() { seed = seed * 1664525 + 1013904223; return seed / 4294967296.0; }
        double Gauss() { double u = 0; for (var i = 0; i < 6; i++) u += Rnd(); return (u - 3) / Math.Sqrt(2); }
        double b0 = 0, b1 = 0, b2 = 0, b3 = 0, b4 = 0, b5 = 0, b6 = 0, br = 0;
        var y = new float[n];
        for (var i = 0; i < n; i++)
        {
            var w = Gauss();
            b0 = 0.99886 * b0 + w * 0.0555179; b1 = 0.99332 * b1 + w * 0.0750759; b2 = 0.96900 * b2 + w * 0.1538520;
            b3 = 0.86650 * b3 + w * 0.3104856; b4 = 0.55000 * b4 + w * 0.5329522; b5 = -0.7616 * b5 - w * 0.0168980;
            var pink = b0 + b1 + b2 + b3 + b4 + b5 + b6 + w * 0.5362; b6 = w * 0.115926;
            br = 0.995 * br + Gauss() * 0.05;
            y[i] = (float)(pink * 0.2 + br * 1.5);
        }
        var rms = Math.Sqrt(y.Average(v => (double)v * v));
        for (var i = 0; i < n; i++) y[i] = (float)(y[i] / rms);
        return y;
    }

    /// <summary>Mowa z pliku testowego, podniesiona do 48 kHz (interpolacja liniowa), RMS mowy = <paramref name="db"/> dBFS.</summary>
    static float[] Speech(double db)
    {
        var raw = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Dane", "mowa-16k.raw"));
        var s16 = new float[raw.Length / 2];
        for (var i = 0; i < s16.Length; i++) s16[i] = BitConverter.ToInt16(raw, i * 2) / 32768f;
        var y = new float[s16.Length * 3];
        for (var i = 0; i < y.Length; i++)
        {
            var p = i / 3.0; var k = (int)p; var t = (float)(p - k);
            y[i] = s16[k] * (1 - t) + s16[Math.Min(k + 1, s16.Length - 1)] * t;
        }
        var rms = Math.Sqrt(y.Average(v => (double)v * v));
        var gain = Math.Pow(10, db / 20) / rms;
        for (var i = 0; i < y.Length; i++) y[i] = (float)(y[i] * gain);
        return y;
    }

    static double Db(ReadOnlySpan<float> s) => Pcm.Db(s);

    /// <summary>1,5 s samego szumu, mowa z szumem, 1,5 s samego szumu. Zwraca sygnał, czystą mowę (na tej samej osi) i zakres mowy.</summary>
    static (float[] Mix, float[] Clean, int From, int To) Sample(double noiseDb = -32, double speechDb = -24)
    {
        var speech = Speech(speechDb);
        int lead = Rate * 3 / 2, n = lead + speech.Length + lead;
        var noise = Fan(n);
        var ng = (float)Math.Pow(10, noiseDb / 20);
        var mix = new float[n]; var clean = new float[n];
        for (var i = 0; i < n; i++) mix[i] = noise[i] * ng;
        for (var i = 0; i < speech.Length; i++) { mix[lead + i] += speech[i]; clean[lead + i] = speech[i]; }
        return (mix, clean, lead, lead + speech.Length);
    }

    /// <summary>Ramki po 480 próbek przez RNNoise (opcjonalnie z bramką VAD); wyjście −1…1.</summary>
    static float[] Run(float[] x, string? gate, out double msPerFrame)
    {
        using var r = new Rnnoise();
        var vg = gate is null ? null : new VadGate(gate);
        var y = new float[x.Length];
        var f = new short[480];
        var sw = Stopwatch.StartNew(); var frames = 0;
        for (var o = 0; o + 480 <= x.Length; o += 480, frames++)
        {
            for (var i = 0; i < 480; i++) f[i] = Pcm.ToShort(x[o + i]);
            var vad = r.Process(f);
            vg?.Apply(f, vad);
            for (var i = 0; i < 480; i++) y[o + i] = f[i] / 32768f;
        }
        msPerFrame = sw.Elapsed.TotalMilliseconds / Math.Max(1, frames);
        return y;
    }

    [RnnoiseFact]
    public void RnnoiseTlumiSzumOPonad20dBIZostawiaMowe()
    {
        Assert.True(Rnnoise.Available, "Brak biblioteki RNNoise: " + Rnnoise.LoadError);
        var (mix, clean, from, to) = Sample();
        var outp = Run(mix, null, out var ms);
        // szum: ostatnia sekunda samego szumu (po zdaniu — RNNoise ma już za sobą rozruch)
        var tail = new Range(mix.Length - Rate, mix.Length);
        var inDb = Db(mix.AsSpan()[tail]); var outDb = Db(outp.AsSpan()[tail]);
        // mowa: poziom w zdaniu (RNNoise opóźnia o 10 ms — bez znaczenia dla poziomu)
        var cleanDb = Db(clean.AsSpan(from, to - from)); var speechOut = Db(outp.AsSpan(from, to - from));
        log.WriteLine($"RNNoise: szum {inDb:0.0} → {outDb:0.0} dBFS (−{inDb - outDb:0.0} dB), mowa {cleanDb:0.0} → {speechOut:0.0} dBFS, {ms:0.000} ms na ramkę 10 ms ({ms / 10 * 100:0.0}% rdzenia)");
        Assert.True(inDb - outDb >= 20, $"tłumienie szumu tylko {inDb - outDb:0.0} dB");
        Assert.InRange(speechOut - cleanDb, -6, 3); // mowa zostaje (nie ścichła o więcej niż 6 dB)
        Assert.True(ms < 3, $"RNNoise za wolny: {ms:0.00} ms na ramkę (czy biblioteka ma -DDISABLE_DEBUG_FLOAT?)");
    }

    [RnnoiseFact]
    public void BramkaAiDokladaCiszeMiedzySlowami()
    {
        var (mix, clean, from, to) = Sample();
        var plain = Run(mix, null, out _);
        var ai = Run(mix, "ai", out _);
        var max = Run(mix, "max", out _);
        var tail = new Range(mix.Length - Rate, mix.Length);
        double inDb = Db(mix.AsSpan()[tail]), p = Db(plain.AsSpan()[tail]), a = Db(ai.AsSpan()[tail]), m = Db(max.AsSpan()[tail]);
        double cleanDb = Db(clean.AsSpan(from, to - from)), aiSpeech = Db(ai.AsSpan(from, to - from)), maxSpeech = Db(max.AsSpan(from, to - from));
        log.WriteLine($"szum w przerwie: wejście {inDb:0.0}, RNNoise {p:0.0}, AI {a:0.0}, AI Max {m:0.0} dBFS; mowa {cleanDb:0.0} → AI {aiSpeech:0.0}, AI Max {maxSpeech:0.0} dBFS");
        Assert.True(inDb - a >= 20 && a <= p + 0.5, $"AI: szum {a:0.0} dBFS");
        Assert.True(m <= a + 0.5, $"AI Max nie cichszy od AI ({m:0.0} vs {a:0.0})");
        Assert.InRange(aiSpeech - cleanDb, -6, 3);
        Assert.InRange(maxSpeech - cleanDb, -8, 3);
    }

    [RnnoiseFact]
    public void SilnikGlosuWTrybieAiWycinaSzumZMikrofonu()
    {
        // cała droga mikrofonu bez serwera: PushMic → (bez filtra WebRTC) → RNNoise + bramka → poziom mikrofonu
        var (mix, _, _, _) = Sample();
        double Tail(string mode)
        {
            var v = new VoiceEngine();
            v.Options = new VoiceOptions { NoiseMode = mode, EchoCancellation = false, AutoGain = false };
            var levels = new List<double>();
            for (var o = 0; o + 480 <= mix.Length; o += 480) { v.PushMic(mix.AsSpan(o, 480)); levels.Add(v.MicDb); }
            Assert.Equal(mode, v.NoiseActive);
            var last = levels.TakeLast(100).ToList(); // ostatnia sekunda: sam szum
            return 10 * Math.Log10(last.Average(d => Math.Pow(10, d / 10)));
        }
        double off = Tail("off"), ai = Tail("ai");
        log.WriteLine($"mikrofon (sam szum): bez tłumienia {off:0.0} dBFS, AI {ai:0.0} dBFS");
        Assert.True(off - ai >= 20, $"w trybie AI szum ścichł tylko o {off - ai:0.0} dB");
    }
}
