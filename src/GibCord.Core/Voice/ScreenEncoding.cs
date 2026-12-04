namespace GibCord.Core.Voice;

// ───────────────────────── 6.10: transmisja ekranu kodowana kartą graficzną ─────────────────────────
// Okno (GibCord.App) koduje obraz kartą graficzną (Media Foundation) i podaje gotowe H.264 do LiveKit (EncodedVideoSource).
// Tu jest logika bez Windowsa, sprawdzana testami także na Linuksie: ramki Annex-B, wybór drogi (karta / procesor),
// prośby o klatkę kluczową i przepływność z oceny łącza.

/// <summary>Jeden NAL w ramce Annex-B: typ (nal_unit_type), początek treści (bez start code) i długość.</summary>
public readonly record struct H264Nal(int Type, int Start, int Length);

/// <summary>Zestawy parametrów (SPS, PPS) z ostatniej klatki kluczowej — dokładane przed IDR, gdy koder ich nie powtórzył.</summary>
public sealed class H264Params
{
    public List<byte[]> Sps { get; } = [];
    public List<byte[]> Pps { get; } = [];
    public bool Ready => Sps.Count > 0 && Pps.Count > 0;
    public void Clear() { Sps.Clear(); Pps.Clear(); }
}

/// <summary>
/// Ramki H.264 w zapisie Annex-B (start code 00 00 01 albo 00 00 00 01 przed każdym NAL), tak jak oddaje je koder Media Foundation.
/// LiveKit (gotowe H.264) chce całej ramki (access unit) i przy każdej klatce kluczowej SPS + PPS — bez nich spóźniony widz nie zdekoduje obrazu.
/// </summary>
public static class H264AnnexB
{
    public const int NalSlice = 1, NalIdr = 5, NalSei = 6, NalSps = 7, NalPps = 8, NalAud = 9, NalEndSeq = 10, NalEndStream = 11, NalFiller = 12;
    static readonly byte[] StartCode = [0, 0, 0, 1];

    /// <summary>NAL-e ramki w kolejności. Zera na końcu NAL (część 4-bajtowego start code albo trailing_zero_8bits) nie należą do NAL.</summary>
    public static List<H264Nal> Split(ReadOnlySpan<byte> d)
    {
        var res = new List<H264Nal>();
        var payload = -1;
        var i = 0;
        while (i + 2 < d.Length)
        {
            var k = d[i..].IndexOf(StartCode.AsSpan(1)); // 00 00 01
            if (k < 0) break;
            i += k;
            if (payload >= 0) Add(res, d, payload, i);
            payload = i + 3;
            i += 3;
        }
        if (payload >= 0) Add(res, d, payload, d.Length);
        return res;

        static void Add(List<H264Nal> res, ReadOnlySpan<byte> d, int s, int e)
        {
            while (e > s && d[e - 1] == 0) e--;
            if (e > s) res.Add(new H264Nal(d[s] & 0x1f, s, e - s));
        }
    }

    /// <summary>Czy ramka zawiera klatkę IDR (klatkę kluczową, od której widz może zacząć).</summary>
    public static bool HasIdr(ReadOnlySpan<byte> d)
    {
        foreach (var n in Split(d)) if (n.Type == NalIdr) return true;
        return false;
    }

    /// <summary>
    /// Ramka do wysłania przez LiveKit: bez AUD, SEI, wypełnienia i znaczników końca; przed każdą klatką IDR — SPS i PPS
    /// (z tej ramki albo z pamięci <paramref name="ps"/>). Same SPS/PPS bez obrazu tylko trafiają do pamięci (zwraca null).
    /// <paramref name="key"/> = klatka kluczowa (IDR). Gdy przed pierwszą IDR nie było jeszcze SPS/PPS, ramka idzie bez nich
    /// (widz poprosi o następną klatkę kluczową).
    /// </summary>
    public static byte[]? Prepare(ReadOnlySpan<byte> au, H264Params ps, out bool key)
    {
        key = false;
        var nals = Split(au);
        bool vcl = false, sps = false, pps = false;
        foreach (var n in nals)
        {
            switch (n.Type)
            {
                case NalIdr: key = true; vcl = true; break;
                case >= 1 and <= 4: vcl = true; break; // zwykły wycinek (i części — nie w profilu Baseline)
                case NalSps:
                    if (!sps) ps.Sps.Clear();
                    sps = true; ps.Sps.Add(au.Slice(n.Start, n.Length).ToArray()); break;
                case NalPps:
                    if (!pps) ps.Pps.Clear();
                    pps = true; ps.Pps.Add(au.Slice(n.Start, n.Length).ToArray()); break;
            }
        }
        if (!vcl) return null;
        var size = 0;
        if (key) { foreach (var b in ps.Sps) size += 4 + b.Length; foreach (var b in ps.Pps) size += 4 + b.Length; }
        foreach (var n in nals) if (Keep(n.Type)) size += 4 + n.Length;
        var o = new byte[size];
        var at = 0;
        if (key)
        {
            foreach (var b in ps.Sps) Put(b);
            foreach (var b in ps.Pps) Put(b);
        }
        foreach (var n in nals) if (Keep(n.Type)) Put(au.Slice(n.Start, n.Length));
        return o;

        void Put(ReadOnlySpan<byte> nal)
        {
            StartCode.CopyTo(o, at); at += 4;
            nal.CopyTo(o.AsSpan(at)); at += nal.Length;
        }
        // SPS i PPS już są na początku (przy IDR); bez AUD, SEI (dane kodera), końców sekwencji i wypełnienia
        static bool Keep(int t) => t is not (NalSps or NalPps or NalAud or NalSei or NalEndSeq or NalEndStream or NalFiller);
    }
}

/// <summary>Wybór drogi kodowania transmisji: karta graficzna (gotowe H.264) albo procesor (dzisiejsza droga, OpenH264 w LiveKit).</summary>
public sealed record ScreenEncoderDecision(bool Gpu, string Reason);

public static class ScreenEncoderChoice
{
    /// <summary>Wartości ustawienia „Kodowanie transmisji”.</summary>
    public const string Auto = "auto", Cpu = "cpu";
    /// <summary>Po tylu awariach karty w trakcie transmisji (od uruchomienia aplikacji) zostajemy przy procesorze.</summary>
    public const int MaxFailures = 2;

    /// <summary>Powody drogi procesorem (pole „koderPowod” w raporcie transmisji).</summary>
    public const string ReasonSetting = "ustawienie", ReasonEncrypted = "szyfrowanie", ReasonFailures = "karta-zawiodla",
        ReasonNoEncoder = "brak-kodera", ReasonInitFailed = "blad-startu", ReasonCrashed = "awaria", ReasonAuto = "auto";

    /// <summary>
    /// Przed transmisją: „Zawsze procesor” → procesor; rozmowa szyfrowana → procesor (gotowe H.264 + E2EE w Livekit.Rtc.Dotnet 0.1.8
    /// nie daje się odszyfrować u widzów); karta zawiodła już <see cref="MaxFailures"/> razy → procesor; inaczej próbujemy karty.
    /// Brak kodera sprzętowego albo błąd startu rozstrzyga dopiero próba (wtedy też procesor).
    /// </summary>
    public static ScreenEncoderDecision Decide(string? pref, bool encrypted, int gpuFailures)
    {
        if (pref == Cpu) return new(false, ReasonSetting);
        if (encrypted) return new(false, ReasonEncrypted);
        if (gpuFailures >= MaxFailures) return new(false, ReasonFailures);
        return new(true, ReasonAuto);
    }

    /// <summary>Ustawienie z pliku: tylko znane wartości (inne = automatycznie).</summary>
    public static string Normalize(string? pref) => pref == Cpu ? Cpu : Auto;

    /// <summary>Producent karty z identyfikatora sprzętu Media Foundation („VEN_1002” itp.).</summary>
    public static string Vendor(string? venId) => (venId ?? "").ToUpperInvariant() switch
    {
        var v when v.Contains("1002") || v.Contains("1022") => "AMD",
        var v when v.Contains("10DE") => "NVIDIA",
        var v when v.Contains("8086") => "Intel",
        var v when v.Contains("5143") => "Qualcomm",
        "" => "",
        var v => v,
    };
}

/// <summary>
/// Sterowanie koderem karty z podpowiedzi LiveKit (<c>EncodedVideoSource.TakeFeedback</c>): prośby o klatkę kluczową (nowy widz,
/// zgubione pakiety) i docelowa przepływność z oceny łącza. Klatki kluczowe najwyżej co <see cref="KeyGapMs"/> ms (burza próśb
/// po utracie pakietów nie zalewa łącza dużymi klatkami), przepływność w granicach [<see cref="MinBps"/>, <see cref="MaxBps"/>],
/// zmiana dopiero o ≥ 5% (bez ciągłego przestawiania kodera). Klatki na sekundę: mniej, gdy ocena łącza tak każe.
/// </summary>
public sealed class EncoderRate
{
    public const int KeyGapMs = 300;
    public const uint FloorBps = 250_000;
    /// <summary>Start niżej niż maksimum — ocena łącza w LiveKit zaczyna od ok. 2–3 Mb/s i podnosi, gdy łącze pozwala.</summary>
    public const uint StartBps = 2_500_000;

    public uint MaxBps { get; private set; }
    public uint MinBps { get; }
    public int MaxFps { get; private set; }
    /// <summary>Przepływność, na której pracuje koder.</summary>
    public uint Bitrate { get; private set; }
    /// <summary>Klatki na sekundę z oceny łącza (0 = brak podpowiedzi).</summary>
    public double TargetFps { get; private set; }
    public int KeyRequests { get; private set; }
    public int KeysForced { get; private set; }
    public uint? LastTargetBps { get; private set; }

    long _lastKey = long.MinValue / 2, _lastAdmit = long.MinValue / 2;
    bool _keyPending;

    public EncoderRate(uint maxBps, int maxFps)
    {
        MaxBps = Math.Max(FloorBps, maxBps);
        MinBps = Math.Min(FloorBps, MaxBps);
        MaxFps = Math.Max(1, maxFps);
        Bitrate = Math.Min(MaxBps, StartBps);
    }

    /// <summary>Nowa podpowiedź LiveKit. Zwraca: czy wymusić klatkę kluczową teraz i nową przepływność kodera (null = bez zmiany).</summary>
    public (bool Key, uint? Bitrate) OnFeedback(bool keyRequested, ulong? targetBps, double? fps, long nowMs)
    {
        if (keyRequested) { _keyPending = true; KeyRequests++; }
        var key = false;
        if (_keyPending && nowMs - _lastKey >= KeyGapMs) { key = true; _keyPending = false; _lastKey = nowMs; KeysForced++; }
        uint? br = null;
        if (targetBps is { } t and > 0)
        {
            LastTargetBps = (uint)Math.Min(t, uint.MaxValue);
            var want = (uint)Math.Clamp(t, MinBps, MaxBps);
            if (Math.Abs((double)want - Bitrate) >= Bitrate * 0.05) { Bitrate = want; br = want; }
        }
        if (fps is { } f && f > 0 && !double.IsNaN(f)) TargetFps = f;
        return (key, br);
    }

    /// <summary>Czujnik cięcia albo zmiana jakości: nowe maksimum (np. 720p) — przepływność schodzi od razu, gdy była wyżej.</summary>
    public uint? SetLimits(uint maxBps, int maxFps)
    {
        MaxBps = Math.Max(MinBps, maxBps);
        MaxFps = Math.Max(1, maxFps);
        if (Bitrate > MaxBps) { Bitrate = MaxBps; return Bitrate; }
        return null;
    }

    /// <summary>Koder sam zrobił klatkę kluczową (start, zmiana rozmiaru) — następna wymuszona najwcześniej po <see cref="KeyGapMs"/>.</summary>
    public void KeyProduced(long nowMs) => _lastKey = nowMs;

    /// <summary>Czy kodować tę klatkę z ekranu: ocena łącza może chcieć mniej klatek niż ustawienie (z zapasem 15% na nierówne odstępy).</summary>
    public bool Admit(long nowMs)
    {
        var fps = TargetFps > 0 ? Math.Min(MaxFps, TargetFps) : MaxFps;
        if (fps >= MaxFps) { _lastAdmit = nowMs; return true; }
        if (nowMs - _lastAdmit < 1000.0 / fps * 0.85) return false;
        _lastAdmit = nowMs;
        return true;
    }
}

/// <summary>
/// 6.10: strażnik kodera karty — karta idzie domyślnie do wszystkich, więc każda podejrzana sytuacja kończy się przejściem na procesor:
/// koder nie oddaje ramek przez <see cref="StallMs"/> ms mimo podawanych klatek (na starcie albo w trakcie), wywołanie kodera wisi
/// tyle samo, nie ma klatki kluczowej (IDR) w ciągu <see cref="KeyMs"/> ms od startu albo od wymuszenia, albo kilka pustych / niepoprawnych
/// ramek z rzędu. Nieruchomy ekran to nie błąd: bez nowych klatek z ekranu (Windows.Graphics.Capture nic nie przysyła) strażnik czeka.
/// Wątki: przechwytywanie (Input), koder (Output), zegar (Check) — dlatego blokada.
/// </summary>
public sealed class EncoderWatchdog
{
    public const int StallMs = 3000, KeyMs = 2000, GarbageLimit = 3, KeyOutputs = 3;
    /// <summary>Powody przejścia na procesor (pole „koderPowod” w raporcie).</summary>
    public const string NoOutputAtStart = "brak-ramek-na-starcie", Stalled = "koder-stanal", Hung = "koder-zawisl",
        NoKeyAtStart = "brak-idr-na-starcie", NoKeyOnRequest = "brak-idr-na-prosbe", Garbage = "puste-ramki";

    readonly object _lock = new();
    long _waitSince = -1, _keySince = -1, _busySince = -1;
    int _outstanding, _sinceKey, _garbage;
    bool _keyWanted = true;

    public long Inputs { get; private set; }
    public long Outputs { get; private set; }
    public long Keys { get; private set; }

    /// <summary>Nowy koder (start albo nowy rozmiar): znowu czekamy na pierwszą IDR.</summary>
    public void Restart()
    {
        lock (_lock) { _waitSince = -1; _keySince = -1; _busySince = -1; _outstanding = 0; _sinceKey = 0; _keyWanted = true; _garbage = 0; Inputs = 0; Outputs = 0; Keys = 0; }
    }

    /// <summary>Wywołanie kodera (konwersja + podanie klatki) zaczyna się / kończy.</summary>
    public void Busy(bool on, long now) { lock (_lock) _busySince = on ? now : -1; }

    /// <summary>
    /// Klatka podana koderowi (wołać PRZED podaniem — koder programowy oddaje ramkę od razu). Czekanie liczy się od drugiej klatki bez
    /// odpowiedzi: koder z opóźnieniem jednej klatki przy nieruchomym ekranie trzyma ostatnią, i to nie jest awaria.
    /// </summary>
    public void Input(long now)
    {
        lock (_lock)
        {
            Inputs++;
            if (++_outstanding == 2) _waitSince = now;
            if (_keyWanted && _keySince < 0) { _keySince = now; _sinceKey = 0; }
        }
    }

    /// <summary>Wymuszona klatka kluczowa (prośba widza) — ma przyjść w ciągu <see cref="KeyMs"/> ms od następnej klatki z ekranu.</summary>
    public void KeyForced()
    {
        lock (_lock) if (!_keyWanted) { _keyWanted = true; _keySince = -1; }
    }

    /// <summary>Ramka z kodera (surowa, Annex-B). Pusta albo bez żadnego NAL = śmieć.</summary>
    public void Output(ReadOnlySpan<byte> raw, long now)
    {
        List<H264Nal> nals = raw.Length == 0 ? [] : H264AnnexB.Split(raw);
        var key = false;
        foreach (var n in nals) if (n.Type == H264AnnexB.NalIdr) key = true;
        lock (_lock)
        {
            if (nals.Count == 0) { _garbage++; return; }
            _garbage = 0;
            Outputs++;
            if (--_outstanding < 2) { _outstanding = Math.Max(0, _outstanding); _waitSince = -1; }
            if (key) { Keys++; _keyWanted = false; _keySince = -1; }
            else if (_keySince >= 0) _sinceKey++;
        }
    }

    /// <summary>Null = wszystko w porządku; inaczej powód przejścia na procesor.</summary>
    public string? Check(long now)
    {
        lock (_lock)
        {
            if (_busySince >= 0 && now - _busySince > StallMs) return Hung;
            if (_garbage >= GarbageLimit) return Garbage;
            if (_waitSince >= 0 && now - _waitSince > StallMs) return Outputs == 0 ? NoOutputAtStart : Stalled;
            // brak IDR liczy się, gdy koder oddaje ramki (kilka zwykłych po starcie / wymuszeniu), a kluczowej wciąż nie ma
            if (_keyWanted && _keySince >= 0 && _sinceKey >= KeyOutputs && now - _keySince > KeyMs) return Keys == 0 ? NoKeyAtStart : NoKeyOnRequest;
            return null;
        }
    }
}

/// <summary>
/// 6.10: pamięć awarii karty na tym komputerze (ustawienia lokalne): po <see cref="ScreenEncoderChoice.MaxFailures"/> przejściach na procesor
/// transmisja koduje procesorem aż do następnej wersji aplikacji (nowa wersja = nowa szansa, np. z poprawką).
/// </summary>
public static class GpuFailMemory
{
    /// <summary>Ile awarii liczy się dla tej wersji aplikacji.</summary>
    public static int Count(int stored, string? storedVersion, string version) => storedVersion == version ? Math.Max(0, stored) : 0;

    /// <summary>Kolejna awaria: nowy licznik i wersja do zapisania.</summary>
    public static (int Count, string Version) Record(int stored, string? storedVersion, string version) => (Count(stored, storedVersion, version) + 1, version);
}
