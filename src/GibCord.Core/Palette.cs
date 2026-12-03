using System.Globalization;
using System.Text.Json;

namespace GibCord.Core;

// ───────────────────────── 6.9.1: motywy (5C) — kolory liczone tak samo jak na stronie (js/motywy.js) ─────────────────────────
// Cztery dotychczasowe motywy (glass, midnight, forest, cherry) mają stałe kolory, bez zmian. „light”, 15 nowych i „własny” znają tylko tło
// i akcent — resztę liczy Build() tak, żeby każdy tekst miał kontrast co najmniej 4,5:1. Wszystko tu, bez okien, żeby dało się sprawdzić w testach.

/// <summary>Motyw do wyboru: id (zapisywany w settings.theme), nazwa, opis, tło i akcent (podgląd kafelka).</summary>
public sealed record ThemeDef(string Id, string Name, string Desc, string Bg, string Ac, string? Ac2 = null);

/// <summary>Komplet kolorów motywu (#rrggbb). <see cref="Surf"/> — powierzchnie, na których leży tekst (do dopasowania kolorów nicków i do testów).</summary>
public sealed record Palette
{
    public string Id { get; init; } = "glass";
    public bool Light { get; init; }
    /// <summary>Tło okna i trzy plamy koloru w rogach (Flat = bez plam, np. OLED).</summary>
    public string Base { get; init; } = "#1b1531";
    public string B1 { get; init; } = "#1d6b74";
    public string B2 { get; init; } = "#6b2d7c";
    public string B3 { get; init; } = "#c6653f";
    public bool Flat { get; init; }
    /// <summary>Tekst i jego dwa słabsze odcienie (przezroczystość tekstu).</summary>
    public string Ink { get; init; } = "#f6f2fb";
    public double Mu { get; init; } = .62;
    public double Mu2 { get; init; } = .42;
    public string Accent { get; init; } = "#ffb98f";
    public string G1 { get; init; } = "#ffb98f";
    public string G2 { get; init; } = "#e8708f";
    public string OnAccent { get; init; } = "#2a1630";
    public string Surface { get; init; } = "#2a2147";
    public string Page { get; init; } = "#181230";
    /// <summary>Obwódka kropki statusu w kolumnach i karta logowania.</summary>
    public string Ring { get; init; } = "#241c3b";
    public string LoginCard { get; init; } = "#221a3d";
    public string Green { get; init; } = "#6fe3a5";
    public string Red { get; init; } = "#ff6b81";
    public string Red2 { get; init; } = "#ff4d6a";
    public string Yellow { get; init; } = "#f2c45a";
    public string Teal { get; init; } = "#7fd6cc";
    public string Gray { get; init; } = "#8b8599";
    public string Link { get; init; } = "#8fd3ff";
    public string Code { get; init; } = "#ffd2a8";
    public string Mention { get; init; } = "#ffd0b0";
    /// <summary>Kolor, z którego robione są tła wzmianek (przezroczysty).</summary>
    public string MentionBase { get; init; } = "#ffb98f";
    public IReadOnlyList<Rgb> Surf { get; init; } = [];
}

/// <summary>Kolor jako trzy liczby 0–255.</summary>
public readonly record struct Rgb(double R, double G, double B)
{
    public static readonly Rgb White = new(255, 255, 255), Black = new(0, 0, 0);
    public static Rgb Hex(string hex) => ProfileLook.TryRgb(hex, out var r, out var g, out var b) ? new(r, g, b) : new(128, 128, 128);
    public Rgb Round() => new(Math.Round(R), Math.Round(G), Math.Round(B));
    public Rgb Mix(Rgb to, double t) => new(R + (to.R - R) * t, G + (to.G - G) * t, B + (to.B - B) * t);
    public override string ToString()
    {
        static int C(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);
        return string.Create(CultureInfo.InvariantCulture, $"#{C(R):x2}{C(G):x2}{C(B):x2}");
    }
    /// <summary>Względna jasność (WCAG).</summary>
    public double Lum
    {
        get
        {
            static double F(double v) { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
            return 0.2126 * F(R) + 0.7152 * F(G) + 0.0722 * F(B);
        }
    }
    public static double Contrast(Rgb a, Rgb b) { double x = a.Lum, y = b.Lum; return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05); }
    /// <summary>Najgorszy kontrast na podanych powierzchniach.</summary>
    public double Worst(IReadOnlyList<Rgb> on) { var m = double.MaxValue; foreach (var s in on) m = Math.Min(m, Contrast(this, s)); return m; }
    /// <summary>Najmniejsza zmiana w stronę <paramref name="to"/>, przy której na każdej powierzchni jest kontrast ≥ <paramref name="min"/>.</summary>
    public Rgb Fit(IReadOnlyList<Rgb> on, double min, Rgb to)
    {
        for (var i = 0; i <= 50; i++) { var x = Mix(to, i * .02).Round(); if (x.Worst(on) >= min) return x; }
        return to;
    }
    /// <summary>Przyciemnianie, które zostawia kolor żywy (samo mieszanie z czernią robi go brudnym).</summary>
    public Rgb Deep(IReadOnlyList<Rgb> on, double min)
    {
        for (var i = 0; i <= 50; i++)
        {
            var t = i * .02;
            double D(double v) => Math.Round((v * (1 - t) + Math.Max(0, v - 255 * t)) / 2);
            var x = new Rgb(D(R), D(G), D(B));
            if (x.Worst(on) >= min) return x;
        }
        return Black;
    }
    /// <summary>Kolor czytelny na wszystkich powierzchniach: rozjaśniony albo przyciemniony — mniejsza zmiana wygrywa.</summary>
    public Rgb Readable(IReadOnlyList<Rgb> on, double min = 4.5)
    {
        if (Worst(on) >= min) return this;
        Rgb a = Fit(on, min, White), b = Deep(on, min);
        double oa = a.Worst(on), ob = b.Worst(on), l = Lum;
        return oa >= min && ob >= min ? (Math.Abs(a.Lum - l) <= Math.Abs(b.Lum - l) ? a : b) : oa >= ob ? a : b;
    }
    /// <summary>Obrót barwy o <paramref name="deg"/> stopni (drugi kolor przycisków i plam tła).</summary>
    public Rgb Hue(double deg)
    {
        double r = R / 255, g = G / 255, b = B / 255, mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b)), l = (mx + mn) / 2, d = mx - mn;
        if (d < .04) return Mix(new(128, 128, 150), .25);
        var s = d / (1 - Math.Abs(2 * l - 1));
        var h = mx == r ? (g - b) / d % 6 : mx == g ? (b - r) / d + 2 : (r - g) / d + 4;
        h = ((h * 60 + deg) % 360 + 360) % 360;
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        var (rr, gg, bb) = h < 60 ? (c, x, 0d) : h < 120 ? (x, c, 0d) : h < 180 ? (0d, c, x) : h < 240 ? (0d, x, c) : h < 300 ? (x, 0d, c) : (c, 0d, x);
        return new((rr + m) * 255, (gg + m) * 255, (bb + m) * 255);
    }
}

/// <summary>Własny motyw z konta: settings.customTheme = {ac, bg}.</summary>
public sealed record CustomTheme(string Ac, string Bg)
{
    public static readonly CustomTheme Default = new("#7cc7ff", "#10213a");
    public static CustomTheme? From(JsonElement e)
    {
        string? ac = e.Str("ac")?.ToLowerInvariant(), bg = e.Str("bg")?.ToLowerInvariant();
        return ProfileLook.TryRgb(ac, out _, out _, out _) && ProfileLook.TryRgb(bg, out _, out _, out _) ? new(ac!, bg!) : null;
    }
}

/// <summary>
/// Co wynika z ustawień konta: motyw do pokazania (nieznany → zapasowy, bez ruszania konta), zapasowy motyw z settings.theme (widzą go starsze wersje),
/// własne kolory i ikona aplikacji. Puste Theme = konto nie ma zapisanego motywu. ThemeKnown = false: na koncie jest coś z nowszej wersji.
/// </summary>
public readonly record struct LookChoice(string Theme, string Base, CustomTheme Custom, string Icon, bool ThemeKnown);

public static class Themes
{
    public const string Custom = "custom";

    /// <summary>20 gotowych motywów w kolejności jak na stronie.</summary>
    public static readonly ThemeDef[] All =
    [
        new("glass", "Szkło", "morski, śliwka, pomarańcz", "#1b1531", "#ffb98f", "#e8708f"), new("light", "Jasny", "biel i lawenda", "#f5f2f9", "#c4552f", "#e8708f"),
        new("midnight", "Północ", "czysta czerń (OLED)", "#000000", "#ffb98f", "#e8708f"), new("forest", "Las", "zielenie i złoto", "#0f1a14", "#d9ed92", "#76c893"),
        new("cherry", "Wiśnia", "róże i czerwienie", "#1a0a14", "#ffb3c6", "#ff4d6d"),
        new("ocean", "Ocean", "", "#0f1a2e", "#7cc7ff"), new("lawenda", "Lawenda", "", "#1e1636", "#c3a6ff"), new("miod", "Miód", "", "#2b1a0e", "#f2c45a"),
        new("mieta", "Mięta", "", "#0e2626", "#5eead4"), new("lawa", "Lawa", "", "#2a1010", "#ff6b6b"), new("grafit", "Grafit", "", "#16161a", "#e5e5e5"),
        new("neon", "Neon", "", "#0b0b0b", "#22d3ee"), new("zachod", "Zachód", "", "#2b1638", "#fb923c"), new("lod", "Lód", "jasny", "#e9eef6", "#3b82f6"),
        new("brzoskwinia", "Brzoskwinia", "jasny", "#f6efe6", "#e8708f"), new("limonka", "Limonka", "", "#1a1a2e", "#a3e635"), new("malina", "Malina", "", "#26131a", "#f472b6"),
        new("bursztyn", "Bursztyn", "", "#1f2937", "#fbbf24"), new("fuksja", "Fuksja", "", "#241226", "#d946ef"), new("szmaragd", "Szmaragd", "", "#0c1f1a", "#34d399"),
    ];

    /// <summary>Ikony aplikacji (settings.appIcon): ten sam Gibek w sześciu kolorach.</summary>
    public static readonly (string Id, string Name)[] Icons =
        [("domyslna", "Brzoskwinia"), ("morska", "Morska"), ("zielona", "Zielona"), ("szara", "Szara"), ("fioletowa", "Fioletowa"), ("zlota", "Złota")];

    public static ThemeDef? Def(string? id) => Array.Find(All, t => t.Id == id);
    public static bool Known(string? id) => id == Custom || Def(id) is not null;
    /// <summary>Id do użycia na tym komputerze; nieznane (np. z nowszej wersji strony) → „glass”. Nigdy nie zapisujemy go z powrotem na konto.</summary>
    public static string Normalize(string? id) => Known(id) ? id! : "glass";
    public static string NormalizeIcon(string? id) => Array.Exists(Icons, i => i.Id == id) ? id! : "domyslna";

    /// <summary>Pięć motywów znanych także starszym wersjom — tylko te trafiają do settings.theme.</summary>
    public static bool IsOld(string? id) => id is "glass" or "light" or "midnight" or "forest" or "cherry";

    /// <summary>
    /// Odczyt ustawień konta (umowa 6.9 cz. 2, 5C): nowy motyw jest w settings.themeX = {id, base}, a w settings.theme zostaje zapasowy, znany starym
    /// aplikacjom. themeX liczy się tylko, gdy id znamy i base == theme (zmiana motywu w starej aplikacji rozjeżdża base i wygrywa); inaczej theme.
    /// Null, gdy ustawień nie ma wcale.
    /// </summary>
    public static LookChoice? FromSettings(JsonElement settings, CustomTheme? local = null)
    {
        if (settings.ValueKind != JsonValueKind.Object) return null;
        var t = settings.Str("theme");
        var x = settings.Prop("themeX");
        string? xid = x.Str("id"), xbase = x.Str("base");
        var custom = CustomTheme.From(settings.Prop("customTheme")) ?? local ?? CustomTheme.Default;
        var fallback = t is null ? "" : Normalize(t);
        var match = t is not null && xid is not null && xbase == t;
        return new(match && Known(xid) ? xid! : fallback, fallback, custom, NormalizeIcon(settings.Str("appIcon")), (t is null || Known(t)) && !(match && !Known(xid)));
    }

    /// <summary>
    /// Wybór motywu → pola settings, zawsze oba naraz: pięć starych motywów: theme = id, themeX = null; nowe i własny: theme = „glass” albo „light”
    /// (jasny), themeX = {id, base}. Nowe id ani „custom” nigdy nie trafia do settings.theme — stare aplikacje Windows (do 6.8.2) przy nieznanej
    /// wartości przebudowywały okno przy każdej zmianie profilu.
    /// </summary>
    public static Dictionary<string, object?> ToSettings(string id, CustomTheme? custom = null)
    {
        id = Normalize(id);
        if (IsOld(id)) return new() { ["theme"] = id, ["themeX"] = null };
        var c = custom ?? CustomTheme.Default;
        var b = Of(id, c).Light ? "light" : "glass";
        var d = new Dictionary<string, object?> { ["theme"] = b, ["themeX"] = new Dictionary<string, object?> { ["id"] = id, ["base"] = b } };
        if (id == Custom) d["customTheme"] = new Dictionary<string, object?> { ["ac"] = c.Ac, ["bg"] = c.Bg };
        return d;
    }

    /// <summary>
    /// Który motyw pokazać na tym komputerze; null = zostaje obecny. <paramref name="ready"/>: czy serwer ma 6.9.1 (null = jeszcze nie wiadomo, przed /api/info).
    /// Serwer sprzed 6.9.1: jak w starszych wersjach — cztery ciemne motywy z settings.theme, jasny pomijany.
    /// </summary>
    public static string? ToShow(LookChoice look, bool? ready)
    {
        static string? Dark4(string id) => id is "glass" or "midnight" or "forest" or "cherry" ? id : null;
        return look.Theme.Length == 0 ? null : ready switch { true => look.Theme, false => Dark4(look.Base), _ => look.Theme == look.Base ? Dark4(look.Theme) : null };
    }

    /// <summary>
    /// Czy <paramref name="want"/> naprawdę różni się od tego, co już widać. Porównujemy wynik, nie surowy napis z konta: motyw z nowszej wersji, którego
    /// nie znamy, nie może przebudowywać okna przy każdej zmianie profilu.
    /// </summary>
    public static bool Differs(string current, CustomTheme currentCustom, string want, CustomTheme wantCustom) =>
        Normalize(want) is var w && (current != w || w == Custom && currentCustom != wantCustom);

    static readonly Rgb[] SurfGlass = Hexes("#1b1531", "#241c3b", "#2b4254", "#43264f", "#4d3339"), SurfMidnight = Hexes("#000000", "#101015", "#1f1f24"),
        SurfForest = Hexes("#0f1a14", "#1a2b22", "#294a39", "#2f3a2c"), SurfCherry = Hexes("#1a0a14", "#2a0f1f", "#4c1530", "#331146");
    static Rgb[] Hexes(params string[] h) => [.. h.Select(Rgb.Hex)];

    /// <summary>Kolory motywu o podanym id (nieznane → glass). <paramref name="custom"/> — dla motywu „custom”.</summary>
    public static Palette Of(string? id, CustomTheme? custom = null)
    {
        id = Normalize(id);
        switch (id)
        {
            case "glass": return new Palette { Surf = SurfGlass };
            case "midnight":
                return new Palette { Id = id, Base = "#000000", B1 = "#0b0b10", B2 = "#0b0b10", B3 = "#0b0b10", Flat = true, Surface = "#17171e", Page = "#060609", Ring = "#101015", LoginCard = "#17171e", Surf = SurfMidnight };
            case "forest":
                return new Palette { Id = id, Accent = "#b5e48c", G1 = "#d9ed92", G2 = "#76c893", OnAccent = "#13240f", Base = "#0f1a14", B1 = "#2d6a4f", B2 = "#40513b", B3 = "#b08a3a", Surface = "#1d2c23", Page = "#0e1813", Ring = "#1a281f", LoginCard = "#1d2c23", Surf = SurfForest };
            case "cherry":
                return new Palette { Id = id, Accent = "#ff8fab", G1 = "#ffb3c6", G2 = "#ff4d6d", OnAccent = "#33000f", Base = "#1a0a14", B1 = "#7a1238", B2 = "#3c1053", B3 = "#ff6b6b", Surface = "#2c1322", Page = "#170912", Ring = "#26101d", LoginCard = "#2c1322", Surf = SurfCherry };
            case "light": return Build("#f5f2f9", "#c4552f", ("#bfe6ea", "#ead6f5", "#ffd6c2")) with { Id = id };
            case Custom: { var c = custom ?? CustomTheme.Default; return Build(c.Bg, c.Ac) with { Id = id }; }
            default: { var d = Def(id)!; return Build(d.Bg, d.Ac) with { Id = id }; }
        }
    }

    /// <summary>
    /// Tło + akcent → komplet kolorów (jak motywVars() na stronie). Jasne tło = jasny motyw z ciemnym tekstem. Średnio jasne tło jest delikatnie
    /// odsuwane od koloru tekstu, aż wszystko da się przeczytać; plamy w rogach słabną, gdy akcent jest bardzo jasny.
    /// </summary>
    public static Palette Build(string bgHex, string acHex, (string, string, string)? blobs = null)
    {
        Rgb W = Rgb.White, K = new(12, 8, 20), ac = Rgb.Hex(acHex), bg = Rgb.Hex(bgHex);
        var light = Rgb.Contrast(bg, K) >= Rgb.Contrast(bg, W);
        Rgb ink = light ? new(24, 18, 34) : new(250, 248, 253);
        var ac2 = ac.Hue(light ? 24 : -24);
        Rgb g1, g2, g3, solid, page;
        List<Rgb> surf;
        for (var k = 0; ; k++)
        {
            g1 = g2 = g3 = bg;
            for (var t = 1.0; t > .2; t -= .1)
            {
                g1 = bg.Mix(ac, (light ? .16 : .2) * t); g2 = bg.Mix(ac2, (light ? .12 : .17) * t); g3 = bg.Mix(ac.Hue(50), (light ? .1 : .12) * t);
                if (light || Math.Min(Math.Min(Rgb.Contrast(ink, g1.Mix(W, .13)), Rgb.Contrast(ink, g2.Mix(W, .13))), Rgb.Contrast(ink, g3.Mix(W, .13))) >= 8.6) break;
            }
            if (blobs is var (x1, x2, x3)) { g1 = Rgb.Hex(x1); g2 = Rgb.Hex(x2); g3 = Rgb.Hex(x3); }
            solid = light ? bg.Mix(W, .7) : bg.Mix(W, .07);
            page = light ? bg.Mix(W, .5) : bg.Mix(Rgb.Black, .12);
            // tekst leży też na zaznaczeniach: w aplikacji to kolor tekstu z przezroczystością do 0,13 (U.W)
            Rgb[] flat = [bg, g1, g2, g3, solid, page];
            surf = [.. flat.Concat(flat.Select(c => c.Mix(light ? ink : W, .13))).Select(c => c.Round())];
            if (ink.Worst(surf) >= 5.9 || k >= 40) break;
            bg = bg.Mix(light ? W : Rgb.Black, .06);
            if (blobs is not null && light) blobs = (g1.Mix(W, .06).ToString(), g2.Mix(W, .06).ToString(), g3.Mix(W, .06).ToString());
        }
        // słabszy tekst: najmniejsza przezroczystość, przy której zmieszany z powierzchnią dalej ma wymagany kontrast
        double Alpha(double min, double from)
        {
            for (var a = from; a < 1; a += .01)
            {
                var ok = true;
                foreach (var s in surf) if (Rgb.Contrast(s.Mix(ink, a), s) < min) { ok = false; break; }
                if (ok) return Math.Round(a, 2);
            }
            return 1;
        }
        var a1 = ac.Readable(surf);
        Rgb dark = new(20, 12, 26);
        var onAc = dark.Worst([a1]) >= W.Worst([a1]) ? dark : W; // napis na przyciskach w kolorze akcentu
        var away = onAc == W ? Rgb.Black : W;
        Rgb b1 = ac.Fit([onAc], 4.6, away), b2 = ac2.Fit([onAc], 4.6, away);
        string St(string d, string l) => Rgb.Hex(light ? l : d).Readable(surf).ToString();
        var men = light ? a1 : ac.Mix(W, .35).Readable(surf);
        return new Palette
        {
            Light = light, Base = bg.ToString(), B1 = g1.ToString(), B2 = g2.ToString(), B3 = g3.ToString(),
            Ink = ink.ToString(), Mu = Alpha(5.6, .62), Mu2 = Alpha(4.6, .42),
            Accent = a1.ToString(), G1 = b1.ToString(), G2 = b2.ToString(), OnAccent = onAc.ToString(),
            Surface = solid.ToString(), Page = page.ToString(), Ring = bg.Mix(ink, .045).ToString(), LoginCard = solid.ToString(),
            Green = St("#6fe3a5", "#157347"), Red = St("#ff6b81", "#c92a35"), Red2 = light ? "#c92a35" : "#ff4d6a", Yellow = St("#f2c45a", "#8a5a00"), Teal = St("#7fd6cc", "#0f766e"),
            Gray = light ? "#6f6980" : "#8b8599", Link = St("#9fdcff", "#2158b8"), Code = St("#ffd2a8", "#9a3d12"), Mention = men.ToString(), MentionBase = ac.ToString(), Surf = surf,
        };
    }
}
