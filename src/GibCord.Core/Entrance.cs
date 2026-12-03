using System.Text.Json.Serialization;

namespace GibCord.Core;

// ───────────────────────── 6.9.1: dźwięk wejścia (3B) ─────────────────────────
// Serwer decyduje, kiedy i co zagra (S.Entrance.cs), i rozsyła entrance_play. Tu: lista moich wyborów, co pokazać i czy u mnie zagrać.

/// <summary>Jeden wybór: scope „default”, „dm” albo id serwera; kind builtin | sound | upload | off.</summary>
public sealed class EntranceItem
{
    public string Scope { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Builtin { get; set; }
    public long? SoundId { get; set; }
    public long? ServerId { get; set; }
    public string? Name { get; set; }
    public string? Url { get; set; }
    /// <summary>Dźwięk z soundboardu skasowany albo nie ma mnie już na jego serwerze — nic nie gra (domyślny też nie).</summary>
    public bool Missing { get; set; }
}

public sealed class EntranceMax
{
    public double Seconds { get; set; } = 3;
    public long Bytes { get; set; } = 1024 * 1024;
}

/// <summary>GET /api/me/entrance — każda zmiana odpowiada tym samym, a inne moje urządzenia dostają to w ramce entrance_update.</summary>
public sealed class EntranceInfo
{
    public const string Default = "default", Dm = "dm";
    public List<EntranceItem> Items { get; set; } = [];
    public EntranceMax Max { get; set; } = new();

    public EntranceItem? Of(string scope) => Items.Find(i => i.Scope == scope);

    /// <summary>Wybór dla miejsca do pokazania na liście. Dim = nic własnego (szary napis).</summary>
    public (string Text, bool Dim) Label(string scope, Func<long, Sound?> soundById)
    {
        var i = Of(scope);
        if (i is null) return scope == Default ? ("brak", true) : (Of(Default) is { Kind: not "off" } ? "jak domyślny" : "brak", true);
        if (i.Kind == "off") return ("cisza", true);
        if (i.Missing) return ("dźwięk usunięty", true);
        return i.Kind switch
        {
            "builtin" => (BuiltinName(i.Builtin ?? i.Name), false),
            "sound" => ((i.SoundId is long id && soundById(id)?.Emoji is { Length: > 0 } e ? e : "🔊") + " " + (i.Name ?? "dźwięk"), false),
            _ => ("🎵 " + (i.Name ?? "Własny dźwięk"), false),
        };
    }

    /// <summary>Co usłyszą inni po wejściu w tym miejscu (do „posłuchaj”): wyjątek → domyślny → nic. „off” i skasowany dźwięk = cisza.</summary>
    public string? UrlFor(string scope)
    {
        var i = Of(scope) ?? (scope == Default ? null : Of(Default));
        return i is null || i.Kind == "off" || i.Missing ? null : i.Url;
    }

    /// <summary>Wbudowany dźwięk przychodzi z nazwą = kluczem (np. tada) — polską nazwę daje aplikacja.</summary>
    public static string BuiltinName(string? key) => key is not null && GibCordClient.BuiltinSounds.TryGetValue(key, out var b) ? b.Emoji + " " + b.Name : "🔊 " + (key ?? "dźwięk");

    /// <summary>Podpis przy osobie, gdy zagra jej dźwięk wejścia.</summary>
    public static string PlayLabel(string? name) => name is not null && GibCordClient.BuiltinSounds.ContainsKey(name) ? BuiltinName(name) : "🎵 " + (string.IsNullOrWhiteSpace(name) ? "Dźwięk wejścia" : name);
}

/// <summary>Dźwięk wejścia do odtworzenia: głośność już z dźwięku, ucięcie po MaxMs z krótkim ściszeniem.</summary>
public sealed record EntrancePlay(long ChannelId, long UserId, string Url, double Volume, int MaxMs, string Label);

public static class EntranceRules
{
    public const int MaxMs = 3000, FadeMs = 250;

    /// <summary>Długość z ramki, przycięta do 0,5–3 s (cokolwiek przyśle serwer, dłużej niż 3 s nie gra).</summary>
    public static int Clamp(long? ms) => (int)Math.Clamp(ms is > 0 ? ms.Value : MaxMs, 500, MaxMs);

    /// <summary>
    /// Co zrobić z ramką entrance_play. Label = podpis przy osobie, Sound = odtworzyć.
    /// Własny dźwięk słyszę zawsze (chyba że jestem wygłuszony); cudzy znika, gdy wyciszyłem dźwięki wejścia, tę osobę albo ją zablokowałem.
    /// </summary>
    public static (bool Label, bool Sound) Decide(long channelId, long myChannel, long userId, long me, string? url, bool entranceMute, bool userMuted, bool blocked, bool deafened)
    {
        if (myChannel == 0 || channelId != myChannel || url is not { Length: > 0 } || url[0] != '/') return (false, false); // tylko pliki z naszego serwera
        if (userId != me && (entranceMute || userMuted || blocked)) return (false, false);
        return (true, !deafened);
    }

    /// <summary>Głośność w chwili <paramref name="ms"/> od początku: pełna, ostatnie 250 ms ściszanie, potem cisza.</summary>
    public static double Gain(double ms, int maxMs) => ms >= maxMs ? 0 : ms <= maxMs - FadeMs ? 1 : (maxMs - ms) / FadeMs;

    /// <summary>Sprawdzenie własnego pliku przed wysłaniem (serwer długości nie mierzy). Null = w porządku.</summary>
    public static string? CheckFile(string name, long bytes, double seconds, EntranceMax max)
    {
        if (MimeOf(name) is null) return "Wybierz plik MP3, OGG, WEBM albo WAV";
        if (bytes > max.Bytes) return $"Plik ma {Format.Size(bytes)}, a może mieć najwyżej {Format.Size(max.Bytes)}";
        if (seconds <= 0) return "Nie udało się odczytać pliku. Użyj MP3 albo WAV";
        if (seconds > max.Seconds + .06) return $"Dźwięk trwa {seconds.ToString("0.0", Format.Pl)} s, a może najwyżej {max.Seconds.ToString("0.#", Format.Pl)} s. Przytnij go i spróbuj jeszcze raz";
        return null;
    }

    public static string? MimeOf(string file) => Path.GetExtension(file).ToLowerInvariant() switch { ".mp3" => "audio/mpeg", ".ogg" => "audio/ogg", ".webm" => "audio/webm", ".wav" => "audio/wav", _ => null };

    /// <summary>Nazwa dźwięku z nazwy pliku (1–32 znaki).</summary>
    public static string NameOf(string file)
    {
        var n = System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(file), "[_-]+", " ").Trim();
        if (n.Length == 0) return "Własny dźwięk";
        if (n.Length <= 32) return n;
        return (char.IsHighSurrogate(n[31]) ? n[..31] : n[..32]).Trim();
    }
}
