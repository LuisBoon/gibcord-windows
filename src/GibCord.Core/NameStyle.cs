using System.Text.Json;
using System.Text.Json.Serialization;

namespace GibCord.Core;

// ───────────────────────── 6.9.1: styl nicku (2C) i profil na serwerze (6B) ─────────────────────────

/// <summary>
/// Styl nicku: czcionka, jeden albo dwa kolory i efekt. Serwer zapisuje tylko wybór — rysuje aplikacja (też czytelność na tle motywu).
/// Odczyt jest odporny: zły kształt, nieznana czcionka albo efekt z nowszej wersji = wartość domyślna, nigdy błąd całego stanu.
/// </summary>
[JsonConverter(typeof(NameStyleConverter))]
public sealed record NameStyle(string Font = "default", IReadOnlyList<string>? Colors = null, string Fx = "none")
{
    public static readonly (string Id, string Name)[] Fonts = [("default", "Zwykła"), ("fredoka", "Okrągła"), ("pixel", "Piksele"), ("hand", "Odręczna"), ("nunito", "Gruba")];
    public static readonly (string Id, string Name)[] Effects = [("none", "Bez efektu"), ("polysk", "Połysk"), ("neon", "Neon"), ("tecza", "Tęcza")];
    /// <summary>Gotowe pary kolorów do wyboru.</summary>
    public static readonly (string A, string B)[] Presets = [("#ffb98f", "#e8708f"), ("#9ee05a", "#7cc7ff"), ("#c3a6ff", "#ff8fab"), ("#f2c45a", "#ff6b6b"), ("#5eead4", "#3b82f6"), ("#f0abfc", "#818cf8")];

    /// <summary>Zwykły nick (same wartości domyślne) — w profilu ogólnym to samo co brak stylu, na serwerze znaczy „tutaj zwykły nick”.</summary>
    [JsonIgnore] public bool IsPlain => Font == "default" && Fx == "none" && Colors is not { Count: > 0 };

    public static NameStyle? Parse(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var font = e.Str("font") is { } f && Array.Exists(Fonts, x => x.Id == f) ? f : "default";
        var fx = e.Str("fx") is { } x && Array.Exists(Effects, y => y.Id == x) ? x : "none";
        List<string>? colors = null;
        if (e.Prop("colors") is { ValueKind: JsonValueKind.Array } arr && arr.GetArrayLength() is 1 or 2)
        {
            colors = [.. arr.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString()!.ToLowerInvariant() : "")];
            if (!colors.All(c => ProfileLook.TryRgb(c, out _, out _, out _))) colors = null;
        }
        return new(font, colors, fx);
    }

    /// <summary>Kształt do zapisu (PATCH): wszystkie trzy pola; kolory null = kolor jak dotąd.</summary>
    public Dictionary<string, object?> ToPatch() => new() { ["font"] = Font, ["colors"] = Colors is { Count: > 0 } ? Colors : null, ["fx"] = Fx };

    public bool SameAs(NameStyle? o) => o is not null && Font == o.Font && Fx == o.Fx && (Colors ?? []).SequenceEqual(o.Colors ?? [], StringComparer.OrdinalIgnoreCase);
    public static bool Same(NameStyle? a, NameStyle? b) => a is null ? b is null : a.SameAs(b);
}

sealed class NameStyleConverter : JsonConverter<NameStyle?>
{
    public override NameStyle? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => NameStyle.Parse(JsonElement.ParseValue(ref r));
    public override void Write(Utf8JsonWriter w, NameStyle? v, JsonSerializerOptions o)
    {
        if (v is null) { w.WriteNullValue(); return; }
        w.WriteStartObject();
        w.WriteString("font", v.Font);
        w.WritePropertyName("colors");
        if (v.Colors is { Count: > 0 } c) { w.WriteStartArray(); foreach (var x in c) w.WriteStringValue(x); w.WriteEndArray(); } else w.WriteNullValue();
        w.WriteString("fx", v.Fx);
        w.WriteEndObject();
    }
}

/// <summary>Gotowy przepis na narysowanie nicku: przystanki gradientu (jeden = zwykły kolor), poświata i ruch. Kolory już dopasowane do tła.</summary>
public sealed record NamePaint(IReadOnlyList<(double At, string Hex)> Stops, string? Glow, string Anim)
{
    static readonly string[] Rainbow = ["#ff6b6b", "#f2c45a", "#9ee05a", "#7cc7ff", "#c3a6ff", "#ff6b6b"];

    /// <summary>
    /// Null = zostaje dotychczasowy kolor (rola albo kolor osoby), zmienia się najwyżej czcionka. <paramref name="baseHex"/> — ten kolor, potrzebny efektom
    /// bez wybranych kolorów. <paramref name="surf"/> — powierzchnie, na których stoi nick; kolor zbyt bliski tłu jest rozjaśniany albo przyciemniany.
    /// </summary>
    public static NamePaint? Of(NameStyle? st, string? baseHex, IReadOnlyList<Rgb> surf)
    {
        if (st is null || st.IsPlain) return null;
        var light = surf.Count > 0 && surf.Average(s => s.Lum) > .35;
        Rgb ink = light ? new(10, 6, 20) : Rgb.White;
        string Fit(Rgb c) => c.Fit(surf, 4.5, ink).ToString();
        string FitH(string h) => Fit(Rgb.Hex(h));
        if (st.Fx == "tecza") return new([.. Rainbow.Select((h, i) => (i / (double)(Rainbow.Length - 1), FitH(h)))], null, "tecza");
        var cols = st.Colors is { Count: > 0 } c ? c : st.Fx is "polysk" or "neon" ? [ProfileLook.TryRgb(baseHex, out _, out _, out _) ? baseHex! : "#ffb98f"] : null;
        if (cols is null) return null; // sama czcionka
        string a = FitH(cols[0]), b = FitH(cols[^1]);
        if (st.Fx == "polysk") return new([(0, a), (.34, b), (.5, Fit(Rgb.Hex(b).Mix(ink, .72))), (.66, b), (1, a)], null, "polysk");
        // na jasnym tle litery są przyciemnione, ale poświata zostaje w wybranym kolorze — przyciemniona wyglądała jak brudna plama
        if (st.Fx == "neon") return new(a == b ? [(0, a)] : [(0, a), (1, b)], light ? Rgb.Hex(cols[^1]).ToString() : b, "none");
        return new(a == b ? [(0, a)] : [(0, a), (1, b)], null, "none");
    }
}

public static class ServerLook
{
    /// <summary>Wartość „na tym serwerze bez ramki / efektu” (null = jak w profilu ogólnym).</summary>
    public const string None = "none";

    /// <summary>Czy osoba ma na tym serwerze coś osobnego (kropka przy zakładce).</summary>
    public static bool HasOwn(Member? m) => m is not null && (!string.IsNullOrEmpty(m.Nick) || !string.IsNullOrEmpty(m.Avatar) || HasFields(m));
    static bool HasFields(Member m) => m.Banner is not null || m.BannerColor is not null || m.Bio is not null || m.Pronouns is not null || m.Decor is not null || m.ProfileFx is not null || m.ProfileTheme is not null || m.NameStyle is not null;

    /// <summary>Ramka w danym miejscu: z serwera („none” = brak) albo z profilu ogólnego.</summary>
    public static string? Decor(User? u, Member? m) => m?.Decor is { Length: > 0 } d ? d == None ? null : d : u?.Decor;

    /// <summary>
    /// Profil osoby widziany na serwerze: to, co ustawiła tam, na tle profilu ogólnego. Bez osobnych ustawień zwraca tę samą osobę.
    /// Baner łączy się jako całość: obrazek albo kolor z serwera zastępuje i obrazek, i kolor z profilu ogólnego.
    /// (Nazwy pól: na serwerze banner = obrazek, bannerColor = kolor; w profilu ogólnym bannerImage = obrazek, banner = kolor.)
    /// </summary>
    public static User Merge(User u, Member? m)
    {
        if (m is null || !HasFields(m)) return u;
        var o = u.Copy();
        if (m.Banner is not null || m.BannerColor is not null) { o.BannerImage = m.Banner; o.Banner = m.BannerColor; }
        if (!string.IsNullOrEmpty(m.Bio)) o.Bio = m.Bio;
        if (!string.IsNullOrEmpty(m.Pronouns)) o.Pronouns = m.Pronouns;
        o.Decor = Decor(u, m);
        if (m.ProfileFx is { Length: > 0 } fx) o.ProfileFx = fx == None ? null : fx;
        if (ProfileLook.ValidTheme(m.ProfileTheme)) o.ProfileTheme = m.ProfileTheme;
        if (m.NameStyle is not null) o.NameStyle = m.NameStyle;
        return o;
    }

    /// <summary>
    /// Tylko zmienione pola do PATCH …/members/@me/profile. Puste = null (jak w profilu ogólnym), „none” przechodzi dalej (brak na tym serwerze),
    /// styl z samymi wartościami domyślnymi też się zapisuje (na tym serwerze zwykły nick).
    /// </summary>
    public static Dictionary<string, object?> Diff(Member was, Member now)
    {
        var d = new Dictionary<string, object?>();
        static string? N(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        void S(string key, string? a, string? b) { if (N(a) != N(b)) d[key] = N(b); }
        S("bio", was.Bio, now.Bio); S("pronouns", was.Pronouns, now.Pronouns); S("bannerColor", was.BannerColor, now.BannerColor);
        S("decor", was.Decor, now.Decor); S("profileFx", was.ProfileFx, now.ProfileFx);
        List<string>? ta = ProfileLook.ValidTheme(was.ProfileTheme) ? was.ProfileTheme : null, tb = ProfileLook.ValidTheme(now.ProfileTheme) ? now.ProfileTheme : null;
        if (ta is null ? tb is not null : tb is null || !ta.SequenceEqual(tb, StringComparer.OrdinalIgnoreCase)) d["profileTheme"] = tb;
        if (!NameStyle.Same(was.NameStyle, now.NameStyle)) d["nameStyle"] = now.NameStyle?.ToPatch();
        return d;
    }
}
