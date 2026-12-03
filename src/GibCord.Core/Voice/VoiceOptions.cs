namespace GibCord.Core.Voice;

/// <summary>Ustawienia dźwięku (zapisywane razem z resztą ustawień aplikacji).</summary>
public sealed class VoiceOptions
{
    /// <summary>Identyfikator mikrofonu ("" = domyślny w Windowsie).</summary>
    public string InputDevice { get; set; } = "";
    /// <summary>Identyfikator głośników / słuchawek ("" = domyślne w Windowsie).</summary>
    public string OutputDevice { get; set; } = "";
    /// <summary>Głośność mikrofonu 0–2 (1 = bez zmian).</summary>
    public double InputGain { get; set; } = 1;
    /// <summary>Głośność wszystkich osób 0–2.</summary>
    public double OutputVolume { get; set; } = 1;
    /// <summary>"vad" — wykrywanie głosu, "ptt" — naciśnij, aby mówić.</summary>
    public string Mode { get; set; } = "vad";
    /// <summary>Automatyczna czułość (próg dopasowuje się do szumu w pokoju).</summary>
    public bool AutoSens { get; set; } = true;
    /// <summary>Ręczny próg wykrywania głosu w dB (−80 … −10).</summary>
    public double Sens { get; set; } = -50;
    /// <summary>Stare ustawienie (do 6.7): redukcja szumów tak/nie. Czytane tylko, gdy nie ma <see cref="NoiseMode"/> (true → „AI”, false → „Wyłączona”);
    /// trzymane w zgodzie z trybem, żeby starsza wersja aplikacji po cofnięciu dalej coś tłumiła.</summary>
    public bool NoiseSuppression { get; set; } = false; // 6.9.2: domyślnie wyłączona (prośba właściciela)
    string? _noiseMode;
    /// <summary>
    /// 6.8: tłumienie szumów jak na stronie: "off" (Wyłączona) | "browser" (Zwykła — filtr WebRTC) | "ai" (RNNoise + bramka VAD) |
    /// "max" (RNNoise + filtr WebRTC + ostrzejsza bramka). null = jeszcze nie wybrano (ustawienia sprzed 6.8) → <see cref="NoiseChoice"/>.
    /// </summary>
    public string? NoiseMode
    {
        get => _noiseMode;
        set
        {
            _noiseMode = value is "off" or "browser" or "ai" or "max" ? value : null;
            if (_noiseMode is not null) NoiseSuppression = _noiseMode != "off";
            if (_noiseMode is "ai" or "max") NoiseLastAi = _noiseMode;
        }
    }
    /// <summary>Ostatni wybrany tryb AI ("ai" / "max") — szybki przycisk tłumienia wraca do niego po „Zwykła”.</summary>
    public string? NoiseLastAi { get; set; }

    /// <summary>Wybrany tryb (z migracją starego ustawienia: true → „AI”, false → „Wyłączona”).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string NoiseChoice => NoiseMode ?? (NoiseSuppression ? "ai" : "off");

    /// <summary>Tryb faktycznie używany: bez biblioteki RNNoise tryby AI działają jak „Zwykła”.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string NoiseEff => NoiseChoice is "ai" or "max" && !Rnnoise.Available ? "browser" : NoiseChoice;

    /// <summary>Tłumienie szumów AI działa (tryb „AI” albo „AI Max” i jest biblioteka).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NoiseAiOn => NoiseEff is "ai" or "max";

    /// <summary>
    /// Szybki przycisk tłumienia (pasek rozmowy): AI / AI Max → „Zwykła”; „Zwykła” / „Wyłączona” → ostatni tryb AI (domyślnie „AI”).
    /// Zwraca nowy tryb.
    /// </summary>
    public string ToggleAiNoise()
    {
        NoiseMode = NoiseChoice is "ai" or "max" ? "browser" : NoiseLastAi is "max" ? "max" : "ai";
        return NoiseMode!;
    }

    /// <summary>Nazwy trybów tłumienia szumów do okien i dziennika (jak na stronie).</summary>
    public static string NoiseName(string mode) => mode switch { "off" => "Wyłączona", "browser" => "Zwykła", "ai" => "AI", "max" => "AI Max", _ => mode };

    public bool EchoCancellation { get; set; } = false; // 6.9.2: domyślnie wyłączone (prośba właściciela)
    public bool AutoGain { get; set; } = true;
    /// <summary>Klawisz „naciśnij, aby mówić” (kod wirtualnego klawisza Windows, 0 = nie ustawiono).</summary>
    public int PttKey { get; set; }
    /// <summary>Opóźnienie wyłączenia mikrofonu po puszczeniu klawisza (ms).</summary>
    public int PttReleaseMs { get; set; } = 200;
    /// <summary>Głośność transmisji (dźwięk z udostępnionego ekranu) 0–2.</summary>
    public double StreamVolume { get; set; } = 1;
    /// <summary>Głośność poszczególnych osób 0–2 (brak wpisu = 1).</summary>
    public Dictionary<long, double> UserVolume { get; set; } = [];
    /// <summary>Osoby wyciszone tylko u mnie.</summary>
    public HashSet<long> UserMuted { get; set; } = [];
    /// <summary>Wyciszony mikrofon / wyłączony dźwięk (pamiętane między rozmowami, jak na stronie).</summary>
    public bool Muted { get; set; }
    public bool Deafened { get; set; }

    public double VolumeOf(long uid) => UserVolume.TryGetValue(uid, out var v) ? Math.Clamp(v, 0, 2) : 1;
}

/// <summary>Ramka <c>voice_media</c> / odpowiedź POST /voice/token → <see cref="VoiceMedia"/>.</summary>
public static class VoiceMediaJson
{
    public static VoiceMedia? Parse(System.Text.Json.JsonElement e)
    {
        if (e.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        var url = e.Str("url"); var token = e.Str("token");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token)) return null;
        var cid = e.Long("channelId") ?? 0;
        return new VoiceMedia(cid, url, token, e.Str("room") ?? $"gc-{cid}", e.Str("identity") ?? "", e.Bool("e2ee") == true);
    }
}
