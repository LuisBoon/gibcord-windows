using System.Runtime.InteropServices;

namespace GibCord.Core.Voice;

/// <summary>
/// 6.8: tłumienie szumów AI — RNNoise 0.2 (xiph, licencja BSD-3-Clause, model „little”) z natywnej biblioteki
/// <c>rnnoise.dll</c> (Windows, budowana w CI: native/rnnoise/buduj-rnnoise.ps1) albo <c>librnnoise.so</c> (Linux — testy rdzenia).
/// Ramka = 480 próbek mono 48 kHz (10 ms) — dokładnie tyle, ile <see cref="VoiceEngine.FrameSamples"/>.
/// Gdy biblioteki nie ma albo nie pasuje, <see cref="Available"/> = false (powód w <see cref="LoadError"/>), a silnik zostaje przy filtrze WebRTC.
/// Jeden obiekt = jeden strumień. <see cref="Process"/> i <see cref="Dispose"/> mogą przyjść z różnych wątków (mikrofon i zamykanie) — chroni je blokada.
/// </summary>
public sealed unsafe class Rnnoise : IDisposable
{
    public const int Frame = 480;
    const string Lib = "rnnoise";

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr rnnoise_create(IntPtr model);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern void rnnoise_destroy(IntPtr st);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern float rnnoise_process_frame(IntPtr st, float* outp, float* inp);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] static extern int rnnoise_get_frame_size();

    static string? _loadError;
    static readonly Lazy<bool> _ok = new(() =>
    {
        try
        {
            var n = rnnoise_get_frame_size();
            if (n == Frame) return true;
            _loadError = $"biblioteka ma ramkę {n} zamiast {Frame} próbek";
        }
        catch (Exception ex) { _loadError = $"{ex.GetType().Name}: {ex.Message}"; } // brak pliku, zła architektura, brak funkcji
        return false;
    });

    /// <summary>Czy natywna biblioteka jest i pasuje (sprawdzane raz, bez wyjątków).</summary>
    public static bool Available => _ok.Value;
    /// <summary>Dlaczego biblioteka się nie wczytała (do dziennika); null, gdy działa.</summary>
    public static string? LoadError => _ok.Value ? null : _loadError;

    readonly object _lock = new();
    readonly float[] _buf = new float[Frame];
    IntPtr _st;

    public Rnnoise()
    {
        if (!Available) throw new DllNotFoundException("rnnoise: " + LoadError);
        _st = rnnoise_create(IntPtr.Zero); // IntPtr.Zero = model wbudowany w bibliotekę
        if (_st == IntPtr.Zero) throw new OutOfMemoryException("rnnoise_create");
    }

    /// <summary>
    /// Odszumia ramkę 16-bit w miejscu i zwraca prawdopodobieństwo mowy (0–1) — dla bramki głosu.
    /// RNNoise liczy w skali int16 (−32768…32767) na float, więc tylko rzutujemy, bez dzielenia.
    /// </summary>
    public float Process(Span<short> pcm)
    {
        if (pcm.Length != Frame) throw new ArgumentException("ramka musi mieć 480 próbek", nameof(pcm));
        lock (_lock)
        {
            if (_st == IntPtr.Zero) return 1f; // już zamknięty — dźwięk bez zmian
            for (var i = 0; i < Frame; i++) _buf[i] = pcm[i];
            float vad;
            fixed (float* p = _buf) vad = rnnoise_process_frame(_st, p, p); // wejście i wyjście mogą być tym samym buforem
            for (var i = 0; i < Frame; i++) pcm[i] = (short)Math.Clamp(MathF.Round(_buf[i]), short.MinValue, short.MaxValue);
            return float.IsFinite(vad) ? Math.Clamp(vad, 0f, 1f) : 0f;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_st == IntPtr.Zero) return;
            rnnoise_destroy(_st);
            _st = IntPtr.Zero;
        }
    }
}

/// <summary>
/// Bramka głosu sterowana VAD z RNNoise — algorytm i progi jak na stronie (gc-rnnoise-worklet.js):
/// między słowami ścisza odszumiony dźwięk do „floor” (AI: −24 dB, AI Max: −50 dB), przy mowie otwiera się w ~2 ms.
/// Klawiatura i stuki w przerwach znikają, a w środku zdania nic nie jest ucinane (bramka trzyma 250–350 ms po mowie).
/// Otwarcie po średniej z 3 ramek (30 ms) — pojedynczy klik klawiatury nie otwiera bramki.
/// </summary>
public sealed class VadGate
{
    readonly float _open, _close, _floor;
    readonly int _holdFrames;
    float _g, _v1, _v2;
    int _hold;

    /// <param name="mode">"ai" albo "max" (<see cref="VoiceOptions.NoiseMode"/>).</param>
    public VadGate(string mode)
    {
        Mode = mode == "max" ? "max" : "ai";
        (_open, _close, _holdFrames, _floor) = Mode == "max" ? (0.6f, 0.3f, 25, 0.003f) : (0.5f, 0.2f, 35, 0.06f);
        _g = _floor;
    }

    public string Mode { get; }
    /// <summary>Wzmocnienie między słowami (0,06 = −24 dB, 0,003 = −50 dB).</summary>
    public float Floor => _floor;
    /// <summary>Bramka otwarta (trwa mowa albo jej podtrzymanie).</summary>
    public bool IsOpen => _hold > 0;

    /// <summary>Stosuje płynne wzmocnienie do ramki; zwraca true, gdy bramka jest otwarta (mowa).</summary>
    public bool Apply(Span<short> pcm, float vad)
    {
        var avg = (vad + _v1 + _v2) / 3; _v2 = _v1; _v1 = vad;
        if (avg >= _open) _hold = _holdFrames; else if (vad < _close && _hold > 0) _hold--;
        float target = _hold > 0 ? 1f : _floor, att = 1f / 96, rel = (1f - _floor) / 2400;
        for (var i = 0; i < pcm.Length; i++)
        {
            _g = target > _g ? MathF.Min(target, _g + att) : MathF.Max(target, _g - rel);
            pcm[i] = (short)(pcm[i] * _g);
        }
        return _hold > 0;
    }
}
