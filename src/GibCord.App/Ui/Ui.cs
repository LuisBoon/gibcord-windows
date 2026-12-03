using System.Globalization;
using GibCord.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.Text;

namespace GibCord.App.Ui;

/// <summary>
/// Kolory i czcionki GibCorda (styl „Szkło”, jak na stronie i w makiecie 1).
/// 6.9.1: 20 motywów + własny, w tym jasne. Kolory liczy rdzeń (<see cref="Themes"/>, sprawdzone testami na kontrast), tu są zamieniane na pędzle.
/// Pędzle Theme.* to wciąż te same obiekty — przy zmianie motywu zmienia się ich kolor, więc nic nie zostaje w starych barwach.
/// </summary>
public static class Theme
{
    static Palette _p = Themes.Of("glass"); // musi być pierwsze: reszta pól z niego korzysta
    /// <summary>Pędzle w kolorze „tekst z przezroczystością” (tła, linie) — odświeżane przy zmianie motywu.</summary>
    static readonly List<(SolidColorBrush B, double A)> _inks = [];

    /// <summary>Czcionka z pliku aplikacji (dwa zapisy adresu: paczka i zwykły folder), potem systemowe.</summary>
    static string FontFile(string file, string family) => $"ms-appx:///Assets/Fonts/{file}#{family}, {new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", file)).AbsoluteUri}#{family}";
    static readonly string AppFonts = FontFile("Sora.ttf", "Sora") + ", Segoe UI Variable Text, Segoe UI, Segoe UI Emoji";
    public static FontFamily Font = new(AppFonts);
    public static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    public static FontFamily Icons => (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"];

    static readonly Dictionary<string, FontFamily> _nameFonts = [];
    /// <summary>
    /// 6.9.1: czcionka nicku (Fredoka, Pixelify Sans, Patrick Hand, Nunito — OFL, licencje obok plików). Litery, których w niej nie ma
    /// (np. ą, ć, ę, ń, ś, ź, ż w Fredoce), biorą się z czcionki aplikacji. Druga nazwa rodziny jest zapasowa: w plikach „zmiennych” Fredoka
    /// i Nunito nazwa podstawowa to „Fredoka Light” / „Nunito ExtraLight”.
    /// </summary>
    public static (FontFamily Family, FontWeight Weight, double Size) NameFont(string? id)
    {
        FontFamily F(string key, params string[] fam)
        {
            if (_nameFonts.TryGetValue(key, out var f)) return f;
            return _nameFonts[key] = new FontFamily(string.Join(", ", fam) + ", " + AppFonts);
        }
        return id switch
        {
            "fredoka" => (F(id, FontFile("Fredoka.ttf", "Fredoka"), FontFile("Fredoka.ttf", "Fredoka Light")), FontWeights.SemiBold, 1),
            "pixel" => (F(id, FontFile("PixelifySans.ttf", "Pixelify Sans")), FontWeights.SemiBold, 1),
            "hand" => (F(id, FontFile("PatrickHand.ttf", "Patrick Hand")), FontWeights.Normal, 1.18),
            "nunito" => (F(id, FontFile("Nunito.ttf", "Nunito"), FontFile("Nunito.ttf", "Nunito ExtraLight")), new FontWeight { Weight = 850 }, 1),
            _ => (Font, FontWeights.Bold, 1),
        };
    }

    static SolidColorBrush N(string hex) => new(U.C(hex));
    static SolidColorBrush Ink(double a) { var b = new SolidColorBrush(InkA(a)); _inks.Add((b, a)); return b; }
    /// <summary>Kolor nakładek: biel na ciemnych motywach, ciemny tekst na jasnych.</summary>
    internal static Color InkA(double a)
    {
        var c = _p.Light ? U.C(_p.Ink) : Colors.White;
        return Color.FromArgb((byte)Math.Round(a * 255), c.R, c.G, c.B);
    }

    public static bool Light => _p.Light;
    /// <summary>Motyw gotowych kontrolek WinUI (pola, paski przewijania, menu).</summary>
    public static ElementTheme El => _p.Light ? ElementTheme.Light : ElementTheme.Dark;
    public static Color FgC => U.C(_p.Ink);
    public static readonly Brush Fg = N(_p.Ink);
    static readonly SolidColorBrush _mu = new(InkA(_p.Mu)), _mu2 = new(InkA(_p.Mu2));
    public static readonly Brush Mu = _mu;
    public static readonly Brush Mu2 = _mu2;
    public static readonly Brush Accent = N(_p.Accent);
    public static readonly Brush OnAccent = N(_p.OnAccent);
    /// <summary>Tekst na stale ciemnym tle (podpisy na obrazie z kamery, ekran Kalamburów) — taki sam w każdym motywie.</summary>
    public static readonly Brush OnDark = N("#f6f2fb");
    public static readonly Brush OnDarkMu = U.WW(.7);
    /// <summary>Litery na stałych jasnych kolorach (awatar bez zdjęcia, plakietki) — ciemne także w jasnych motywach.</summary>
    public static Brush OnColor => _p.Light ? U.B("#2a1630") : OnAccent;
    /// <summary>Podpisy i przyciski leżące na obrazie z kamery albo transmisji; w jasnych motywach jasna karta z ciemnym tekstem.</summary>
    public static Brush OverVideo => _p.Light ? Surface : U.B("#99120c22");
    /// <summary>Pas rozmowy nad czatem w rozmowie prywatnej.</summary>
    public static Brush Strip => _p.Light ? Card : U.B("#33120c22");

    /// <summary>Motyw (jak na stronie): jeden z <see cref="Themes.All"/> albo „custom”.</summary>
    public static string Name { get; private set; } = "glass";
    /// <summary>Własny motyw (dwa kolory) — z konta, zapamiętany na tym komputerze.</summary>
    public static CustomTheme Custom { get; internal set; } = CustomTheme.Default;
    /// <summary>Kolory obecnego motywu (podgląd w ustawieniach, dopasowanie kolorów nicków).</summary>
    public static Palette P => _p;

    /// <summary>Ustawia kolory motywu; nieznany = „glass” (tylko tutaj, konta nie ruszamy). Okno przebudowuje się po zmianie.</summary>
    public static void Apply(string? name, CustomTheme? custom = null)
    {
        if (custom is not null) Custom = custom;
        Name = Themes.Normalize(name);
        _p = Themes.Of(Name, Custom);
        _fit.Clear();
        void Set(Brush b, string hex) => ((SolidColorBrush)b).Color = U.C(hex);
        Set(Fg, _p.Ink); Set(Accent, _p.Accent); Set(OnAccent, _p.OnAccent);
        _mu.Color = InkA(_p.Mu); _mu2.Color = InkA(_p.Mu2);
        Set(Green, _p.Green); Set(Red, _p.Red); Set(Red2, _p.Red2); Set(Yellow, _p.Yellow); Set(Gray, _p.Gray); Set(Teal, _p.Teal);
        Set(Link, _p.Link); Set(Code, _p.Code); Set(Spoiler, _p.Light ? "#3a3346" : "#3d3358");
        Set(MentionFg, _p.Mention);
        Set(MentionBg, "#26" + _p.MentionBase[1..]); Set(MentionedRow, "#14" + _p.MentionBase[1..]);
        foreach (var (b, a) in _inks) b.Color = InkA(a);
        // ciemne nakładki (pasek tytułu, kolumna serwerów, karty): na jasnym motywie delikatny cień w kolorze tekstu
        ((SolidColorBrush)TitleBar).Color = _p.Light ? InkA(.07) : U.C("#6B0A0618");
        ((SolidColorBrush)Rail).Color = _p.Light ? InkA(.06) : U.C("#4D0A0618");
        ((SolidColorBrush)Card).Color = _p.Light ? InkA(.05) : U.C("#4D0A0618");
        Set(Dark, _p.Light || Name is not ("glass" or "midnight" or "forest" or "cherry") ? "#FA" + _p.Surface[1..] : "#FA281F40");
        try { if (Application.Current?.Resources is { } r) ApplyResources(r); } catch (Exception ex) { App.Log("Motyw (zasoby): " + ex.Message); }
    }

    static readonly Dictionary<string, SolidColorBrush> _fit = [];
    /// <summary>
    /// Kolor osoby albo roli czytelny na tle motywu. Cztery dotychczasowe motywy pokazują kolory bez zmian; w nowych i jasnych kolor zbyt bliski tłu
    /// jest rozjaśniany albo przyciemniany (tylko przy rysowaniu).
    /// </summary>
    public static Brush Readable(string hex)
    {
        if (Name is "glass" or "midnight" or "forest" or "cherry" || !ProfileLook.TryRgb(hex, out _, out _, out _)) return U.B(hex);
        if (_fit.TryGetValue(hex, out var b)) return b;
        if (_fit.Count > 500) _fit.Clear();
        return _fit[hex] = N(Rgb.Hex(hex).Readable(_p.Surf).ToString());
    }

    /// <summary>Okienka i karty nad treścią (profil, wydarzenia, ranking, dzwonek, wybór emoji).</summary>
    public static Brush Surface => U.B("#FA" + _p.Surface[1..]);
    /// <summary>Karta logowania na tle okna (półprzezroczysta).</summary>
    public static Brush Glass70 => U.B((_p.Light ? "#D9" : "#B3") + _p.LoginCard[1..]);
    /// <summary>Dymki na dole okna.</summary>
    public static Brush Toast => U.B("#F0" + _p.Surface[1..]);
    /// <summary>Kolor obwódki kropki statusu na awatarach leżących na okienkach.</summary>
    public static string RingHex => _p.Surface;
    /// <summary>Obwódka kropki statusu na awatarach w kolumnach (tło okna).</summary>
    public static string DotRingHex => _p.Ring;
    /// <summary>Tło ustawień na całe okno: kryje czat pod spodem (przy szkle Windows lekko przepuszcza pulpit).</summary>
    public static Brush Page => U.B((GlassOn ? "#F2" : "#FF") + _p.Page[1..]);
    /// <summary>Akcent motywu z przezroczystością (tła zaznaczeń, ramki).</summary>
    public static Brush AccentA(double a) => U.Alpha(_p.Accent, a);
    public static Brush AccentHover => new SolidColorBrush(Mix(U.C(_p.Accent), _p.Light ? Colors.Black : Colors.White, _p.Light ? .12 : .18)); // w jasnych motywach napis na przycisku jest biały, więc przycisk ciemnieje
    public static Brush AccentPressed => new SolidColorBrush(Mix(U.C(_p.Accent), Colors.Black, _p.Light ? .24 : .12));

    static Color Mix(Color c, Color to, double t) => Color.FromArgb(255,
        (byte)Math.Round(c.R + (to.R - c.R) * t), (byte)Math.Round(c.G + (to.G - c.G) * t), (byte)Math.Round(c.B + (to.B - c.B) * t));

    static bool _lightText;
    /// <summary>
    /// Kolory gotowych kontrolek WinUI w barwach motywu zamiast niebieskiego akcentu Windows: przełączniki, podkreślenie aktywnego pola,
    /// zaznaczenie tekstu, suwaki, pola wyboru, przyciski domyślne w okienkach, tło okienek, menu i dymków podpowiedzi.
    /// </summary>
    public static void ApplyResources(ResourceDictionary r)
    {
        var a = U.C(_p.Accent);
        var on = U.C(_p.OnAccent);
        r["SystemAccentColor"] = Mix(a, Colors.Black, .15);
        r["SystemAccentColorLight1"] = Mix(a, Colors.Black, .05);
        r["SystemAccentColorLight2"] = a;
        r["SystemAccentColorLight3"] = Mix(a, Colors.White, .25);
        r["SystemAccentColorDark1"] = Mix(a, Colors.Black, .3);
        r["SystemAccentColorDark2"] = Mix(a, Colors.Black, .45);
        r["SystemAccentColorDark3"] = Mix(a, Colors.Black, .6);

        Brush acc = new SolidColorBrush(a), accHover = AccentHover, accPressed = AccentPressed, onB = new SolidColorBrush(on);
        void Set(Brush b, params string[] keys) { foreach (var k in keys) r[k] = b; }
        Set(acc, "ToggleSwitchFillOn", "ToggleSwitchStrokeOn", "SliderTrackValueFill", "SliderThumbBackground",
            "CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundStrokeChecked", "RadioButtonOuterEllipseCheckedFill", "RadioButtonOuterEllipseCheckedStroke",
            "AccentButtonBackground", "HyperlinkButtonForeground", "ComboBoxItemPillFillBrush", "ProgressBarForeground", "ProgressRingForegroundThemeBrush",
            "ListViewItemSelectionIndicatorBrush", "NavigationViewSelectionIndicatorForeground");
        Set(accHover, "ToggleSwitchFillOnPointerOver", "ToggleSwitchStrokeOnPointerOver", "SliderTrackValueFillPointerOver", "SliderThumbBackgroundPointerOver",
            "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "RadioButtonOuterEllipseCheckedFillPointerOver",
            "RadioButtonOuterEllipseCheckedStrokePointerOver", "AccentButtonBackgroundPointerOver", "HyperlinkButtonForegroundPointerOver");
        Set(accPressed, "ToggleSwitchFillOnPressed", "ToggleSwitchStrokeOnPressed", "SliderTrackValueFillPressed", "SliderThumbBackgroundPressed",
            "CheckBoxCheckBackgroundFillCheckedPressed", "CheckBoxCheckBackgroundStrokeCheckedPressed", "RadioButtonOuterEllipseCheckedFillPressed",
            "RadioButtonOuterEllipseCheckedStrokePressed", "AccentButtonBackgroundPressed", "HyperlinkButtonForegroundPressed");
        Set(onB, "ToggleSwitchKnobFillOn", "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed",
            "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundCheckedPointerOver", "CheckBoxCheckGlyphForegroundCheckedPressed",
            "RadioButtonCheckGlyphFill", "RadioButtonCheckGlyphFillPointerOver", "RadioButtonCheckGlyphFillPressed",
            "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed");
        Set(Transparent, "AccentButtonBorderBrush", "AccentButtonBorderBrushPointerOver", "AccentButtonBorderBrushPressed");
        // zaznaczony tekst: przyciemniony akcent, żeby biały tekst był czytelny
        r["TextControlSelectionHighlightColor"] = new SolidColorBrush(Mix(a, Colors.Black, .45));
        // podkreślenie aktywnego pola: 2 px akcentu na dole (jak w Windows, tylko w kolorze GibCorda)
        var focus = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new(0, 0), EndPoint = new(0, 2), RelativeTransform = new ScaleTransform { ScaleY = -1, CenterY = .5 } };
        focus.GradientStops.Add(new GradientStop { Offset = 1, Color = a });
        focus.GradientStops.Add(new GradientStop { Offset = 1, Color = InkA(.12) });
        r["TextControlElevationBorderFocusedBrush"] = focus;
        // menu, okienka wysuwane i dymki podpowiedzi
        Set(U.B("#F5" + _p.Surface[1..]), "MenuFlyoutPresenterBackground", "FlyoutPresenterBackground", "ToolTipBackground");
        Set(U.W(.12), "MenuFlyoutPresenterBorderBrush", "FlyoutBorderThemeBrush", "ToolTipBorderBrush");
        // menu w stylu okienek GibCorda (wariant A): zaokrąglone jak karty, podświetlenie pozycji jak w listach rozwijanych
        r["OverlayCornerRadius"] = new CornerRadius(12);
        Set(U.W(.08), "MenuFlyoutItemBackgroundPointerOver", "ToggleMenuFlyoutItemBackgroundPointerOver", "MenuFlyoutSubItemBackgroundPointerOver", "MenuFlyoutSeparatorBackground");
        Set(U.W(.12), "MenuFlyoutItemBackgroundPressed", "ToggleMenuFlyoutItemBackgroundPressed", "MenuFlyoutSubItemBackgroundPressed", "MenuFlyoutSubItemBackgroundSubMenuOpened");
        Set(acc, "ToggleMenuFlyoutItemCheckGlyphForeground", "ToggleMenuFlyoutItemCheckGlyphForegroundPointerOver", "ToggleMenuFlyoutItemCheckGlyphForegroundPressed",
            "RadioMenuFlyoutItemCheckGlyphForeground", "RadioMenuFlyoutItemCheckGlyphForegroundPointerOver", "RadioMenuFlyoutItemCheckGlyphForegroundPressed");
        // jasny motyw: okna wyskakujące i dymki biorą kolory z motywu aplikacji (ciemnego), więc tekst ustawiamy wprost; przy powrocie do ciemnego znikają
        string[] text = ["ToolTipForeground", "ToolTipForegroundThemeBrush", "MenuFlyoutItemForeground", "MenuFlyoutItemForegroundPointerOver", "MenuFlyoutItemForegroundPressed",
            "ToggleMenuFlyoutItemForeground", "ToggleMenuFlyoutItemForegroundPointerOver", "ToggleMenuFlyoutItemForegroundPressed", "MenuFlyoutSubItemForeground", "MenuFlyoutSubItemForegroundPointerOver",
            "MenuFlyoutSubItemForegroundPressed", "MenuFlyoutSubItemForegroundSubMenuOpened", "MenuFlyoutSubItemChevron", "MenuFlyoutSubItemChevronPointerOver", "MenuFlyoutSubItemChevronPressed", "MenuFlyoutSubItemChevronSubMenuOpened"];
        if (_p.Light) { foreach (var k in text) r[k] = Fg; _lightText = true; }
        else if (_lightText) { _lightText = false; foreach (var k in text) try { r.Remove(k); } catch { } } // tylko klucze dodane przez nas
    }
    public static readonly Brush Green = N(_p.Green);
    public static readonly Brush Red = N(_p.Red);
    public static readonly Brush Red2 = N(_p.Red2);
    public static readonly Brush Yellow = N(_p.Yellow);
    public static readonly Brush Gray = N(_p.Gray);
    public static readonly Brush Teal = N(_p.Teal);
    public static readonly Brush Link = N(_p.Link);
    public static readonly Brush Code = N(_p.Code);
    public static readonly Brush Spoiler = N("#3d3358");

    public static readonly Brush TitleBar = N("#6B0A0618");
    public static readonly Brush Rail = N("#4D0A0618");
    public static readonly Brush Side = Ink(.045);
    public static readonly Brush Main = Ink(.025);
    public static readonly Brush Members = Ink(.035);
    public static readonly Brush Line = Ink(.07);
    public static readonly Brush Hover = Ink(.07);
    public static readonly Brush Active = Ink(.13);
    public static readonly Brush Input = Ink(.08);
    public static readonly Brush InputLine = Ink(.12);
    public static readonly Brush Card = N("#4D0A0618");
    public static readonly Brush Dark = N("#FA281F40");
    public static readonly Brush MentionBg = N("#26ffb98f");
    public static readonly Brush MentionFg = N("#ffd0b0");
    public static readonly Brush MentionedRow = N("#14ffb98f");
    public static readonly Brush Transparent = new SolidColorBrush(Colors.Transparent);

    public static LinearGradientBrush AccentGradient() => new()
    {
        StartPoint = new(0, 0), EndPoint = new(1, 1),
        GradientStops = { new GradientStop { Color = U.C(_p.G1), Offset = 0 }, new GradientStop { Color = U.C(_p.G2), Offset = 1 } },
    };

    /// <summary>Tło okna: trzy miękkie plamy (morski, śliwkowy, pomarańczowy) na granacie — rysowane raz, bez rozmycia na żywo.</summary>
    /// <summary>Czy system pozwala na szkło: Mica (Windows 11) albo akryl (Windows 10).</summary>
    public static string? GlassKind
    {
        get
        {
            try
            {
                if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported()) return "mica";
                if (Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported()) return "acrylic";
            }
            catch { }
            return null;
        }
    }
    public static bool GlassOn => App.Prefs.WindowsGlass && GlassKind is not null;

    public static Grid Backdrop()
    {
        static Rectangle Blob(string color, double cx, double cy, double rx, double ry) => new()
        {
            Fill = new RadialGradientBrush
            {
                Center = new(cx, cy), GradientOrigin = new(cx, cy), RadiusX = rx, RadiusY = ry,
                GradientStops = { new GradientStop { Color = U.C(color), Offset = 0 }, new GradientStop { Color = U.C("#00" + color[^6..]), Offset = 1 } },
            },
        };
        // szkło Windows: kolory motywu jako półprzezroczysty odcień nad rozmytym pulpitem
        var glass = GlassOn;
        string A(string c, string a) => glass ? "#" + (_p.Light ? "E0" : a) + c[1..] : c; // jasny motyw kryje mocniej — pulpit pod spodem bywa ciemny, a tekst jest ciemny
        var g = new Grid { Background = U.B(A(_p.Base, "8C")), IsHitTestVisible = false };
        if (_p.Flat) return g; // OLED: czysta czerń
        g.Children.Add(Blob(A(_p.B1, "B3"), .08, .08, .62, .75));
        g.Children.Add(Blob(A(_p.B2, "B3"), .92, .14, .58, .70));
        g.Children.Add(Blob(A(_p.B3, "B3"), .70, 1.05, .60, .60));
        return g;
    }

    public static Brush StatusBrush(string status) => status switch
    {
        "online" => Green, "idle" => Yellow, "dnd" => Red, _ => Gray,
    };
}

/// <summary>Krótkie pomocniki do budowania interfejsu w C#.</summary>
public static class U
{
    static readonly Dictionary<string, SolidColorBrush> _brushes = [];

    /// <summary>
    /// 6.4.2: ile pikseli ekranu zajmuje miejsce na obraz (rodzic obrazka × skala ekranu) — obraz z kamery / transmisji
    /// przeliczamy od razu w tym rozmiarze, a nie w pełnym 1080p. (0, 0) = jeszcze nie ułożone, bez ograniczenia.
    /// </summary>
    public static (int W, int H) PixelSize(FrameworkElement img)
    {
        var host = img.Parent as FrameworkElement ?? img;
        var w = Math.Max(img.ActualWidth, host.ActualWidth);
        var h = Math.Max(img.ActualHeight, host.ActualHeight);
        var k = img.XamlRoot?.RasterizationScale ?? 1;
        return w < 8 || h < 8 ? (0, 0) : ((int)(w * k), (int)(h * k));
    }

    public static Color C(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length == 3) h = string.Concat(h.Select(c => $"{c}{c}"));
        if (h.Length == 6) h = "FF" + h;
        if (h.Length != 8 || !uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return Colors.Gray;
        return Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public static SolidColorBrush B(string hex)
    {
        if (_brushes.TryGetValue(hex, out var b)) return b;
        return _brushes[hex] = new SolidColorBrush(C(hex));
    }

    /// <summary>Nakładka z przezroczystością: biała na ciemnych motywach (jak rgba(255,255,255,a) na stronie), ciemna na jasnych.</summary>
    public static SolidColorBrush W(double a) => new(Theme.InkA(a));
    /// <summary>Zawsze biały z przezroczystością — na zdjęciach, filmach i stałych kolorowych tłach.</summary>
    public static SolidColorBrush WW(double a) => new(Color.FromArgb((byte)Math.Round(a * 255), 255, 255, 255));

    public static SolidColorBrush Alpha(string hex, double a) { var c = C(hex); return new SolidColorBrush(Color.FromArgb((byte)Math.Round(a * 255), c.R, c.G, c.B)); }

    public static T With<T>(this T o, Action<T> a) { a(o); return o; }

    static GridLength Len(string d) => d switch
    {
        "auto" => GridLength.Auto,
        "*" => new GridLength(1, GridUnitType.Star),
        _ when d.EndsWith('*') => new GridLength(double.Parse(d[..^1], CultureInfo.InvariantCulture), GridUnitType.Star),
        _ => new GridLength(double.Parse(d, CultureInfo.InvariantCulture)),
    };

    public static Grid Rows(this Grid g, params string[] defs) { foreach (var d in defs) g.RowDefinitions.Add(new RowDefinition { Height = Len(d) }); return g; }
    public static Grid Cols(this Grid g, params string[] defs) { foreach (var d in defs) g.ColumnDefinitions.Add(new ColumnDefinition { Width = Len(d) }); return g; }

    public static T At<T>(this T e, int row = 0, int col = 0, int rowSpan = 1, int colSpan = 1) where T : FrameworkElement
    {
        Grid.SetRow(e, row); Grid.SetColumn(e, col);
        if (rowSpan > 1) Grid.SetRowSpan(e, rowSpan);
        if (colSpan > 1) Grid.SetColumnSpan(e, colSpan);
        return e;
    }

    public static Grid Add(this Grid g, params UIElement?[] els) { foreach (var e in els) if (e is not null) g.Children.Add(e); return g; }
    public static StackPanel Add(this StackPanel p, params UIElement?[] els) { foreach (var e in els) if (e is not null) p.Children.Add(e); return p; }

    public static StackPanel H(double spacing, params UIElement?[] children) =>
        new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing }.Add(children);
    public static StackPanel V(double spacing, params UIElement?[] children) =>
        new StackPanel { Orientation = Orientation.Vertical, Spacing = spacing }.Add(children);

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object> _fill = new();
    /// <summary>Oznacza element, który w <see cref="HG"/> ma dostać resztę miejsca (i ewentualnie skrócić się „…”).</summary>
    public static T Fill<T>(this T e) where T : UIElement { _fill.AddOrUpdate(e, true); return e; }

    /// <summary>
    /// Poziomo jak <see cref="H"/>, ale w siatce: element oznaczony .Fill() (domyślnie ostatni tekst) dostaje resztę szerokości,
    /// więc długi tekst kończy się „…” albo zawija się, zamiast wyjeżdżać poza ramkę. Krótka treść nie rozpycha rzędu (wyrównanie do lewej).
    /// </summary>
    public static Grid HG(double spacing, params UIElement?[] children)
    {
        var items = children.Where(c => c is not null).Select(c => c!).ToList();
        var star = items.FindIndex(c => _fill.TryGetValue(c, out _));
        if (star < 0) star = items.FindLastIndex(c => c is TextBlock);
        var g = new Grid { ColumnSpacing = spacing, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < items.Count; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = i == star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn((FrameworkElement)items[i], i);
            g.Children.Add(items[i]);
        }
        return g;
    }

    public static WrapPanel Add(this WrapPanel p, params UIElement?[] els) { foreach (var e in els) if (e is not null) p.Children.Add(e); return p; }

    public static TextBlock T(string text, double size = 14, FontWeight? weight = null, Brush? fg = null, bool wrap = false) => new()
    {
        Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Foreground = fg ?? Theme.Fg, FontFamily = Theme.Font,
        TextWrapping = wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static FontIcon I(string glyph, double size = 16, Brush? fg = null) => new()
    {
        Glyph = glyph, FontSize = size, FontFamily = Theme.Icons, Foreground = fg ?? Theme.Fg, VerticalAlignment = VerticalAlignment.Center,
    };

    public static Border Box(UIElement? child, Brush? bg = null, double radius = 0, Thickness? pad = null, Brush? border = null, double borderW = 0) => new()
    {
        Child = child, Background = bg, CornerRadius = new CornerRadius(radius), Padding = pad ?? new Thickness(0),
        BorderBrush = border, BorderThickness = new Thickness(borderW), VerticalAlignment = VerticalAlignment.Center,
    };

    public static Thickness Th(double all) => new(all);
    public static Thickness Th(double h, double v) => new(h, v, h, v);
    public static Thickness Th(double l, double t, double r, double b) => new(l, t, r, b);

    /// <summary>Płaski przycisk z ikoną (pasek kanału, pole wpisywania).</summary>
    public static Button IconButton(string glyph, string tip, Action click, double size = 16, double box = 32, Brush? fg = null)
    {
        var b = new Button
        {
            Content = I(glyph, size, fg ?? Theme.Mu), Width = box, Height = box, Padding = Th(0), Background = Theme.Transparent,
            BorderThickness = Th(0), CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(b, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, tip); // czytniki ekranu (Narrator) mówią, co robi przycisk
        b.Resources["ButtonBackgroundDisabled"] = Theme.Transparent;
        b.Resources["ButtonBorderBrushDisabled"] = Theme.Transparent;
        DimWhenDisabled(b);
        b.Click += (_, _) => click();
        return Motion.Pressable(b, .88f);
    }

    /// <summary>Przycisk w kolorze akcentu (gradient brzoskwinia → róż).</summary>
    public static Button Primary(string text, Action click, double height = 40)
    {
        var b = new Button
        {
            Content = T(text, 14, FontWeights.Bold, Theme.OnAccent), Height = height, Padding = Th(18, 0),
            Background = Theme.AccentGradient(), BorderThickness = Th(0), CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        b.Resources["ButtonBackgroundPointerOver"] = Theme.AccentHover;
        b.Resources["ButtonBackgroundPressed"] = Theme.AccentPressed;
        b.Resources["ButtonBackgroundDisabled"] = Theme.AccentGradient();
        DimWhenDisabled(b, .5);
        b.Click += (_, _) => click();
        return Motion.Pressable(b, .96f);
    }

    /// <summary>
    /// Wyłączony przycisk: przygaszony, bez systemowego szarego tła (WinUI dawało wyłączonym przyciskom ramkę,
    /// przez co np. nieaktywna strzałka „w górę” wyglądała na podświetloną).
    /// </summary>
    public static void DimWhenDisabled(Control b, double opacity = .35)
    {
        void Apply() => b.Opacity = b.IsEnabled ? 1 : opacity;
        b.IsEnabledChanged += (_, _) => Apply();
        b.Loaded += (_, _) => Apply(); // IsEnabled ustawione przed pokazaniem nie zawsze wywołuje IsEnabledChanged
        Apply();
    }

    public static Button Ghost(string text, Action click, double height = 36)
    {
        var b = new Button
        {
            Content = T(text, 13, FontWeights.SemiBold), Height = height, Padding = Th(14, 0), Background = U.W(.1),
            BorderThickness = Th(0), CornerRadius = new CornerRadius(10),
        };
        b.Resources["ButtonBackgroundDisabled"] = U.W(.06);
        DimWhenDisabled(b, .5);
        b.Click += (_, _) => click();
        return Motion.Pressable(b, .96f);
    }

    /// <summary>Klikalny wiersz (kanał, rozmowa, osoba): tło przy najechaniu, zaznaczenie, ręka.</summary>
    public static Border Row(UIElement content, Action? click, bool selected = false, double radius = 9, Thickness? pad = null, Thickness? margin = null, Brush? selectedBg = null)
    {
        var bg = selected ? selectedBg ?? Theme.Active : Theme.Transparent;
        var b = new Border { Child = content, Background = bg, CornerRadius = new CornerRadius(radius), Padding = pad ?? Th(10, 0), Margin = margin ?? Th(8, 1) };
        b.PointerEntered += (_, _) => { if (!selected) b.Background = Theme.Hover; };
        b.PointerExited += (_, _) => b.Background = bg;
        if (click is not null)
        {
            b.Tapped += (_, e) => { e.Handled = true; click(); };
            b.IsTabStop = false;
        }
        return b;
    }

    /// <summary>Szkielet wiadomości (pulsuje, dopóki nie przyjdzie treść): kółko awatara, krótka nazwa i linijka tekstu.</summary>
    public static FrameworkElement SkeletonMessage(int i, double avatar = 36)
    {
        double[] widths = [.62, .38, .74, .5, .66, .3];
        var bar = (double w, double h) => new Border { Height = h, Width = w, CornerRadius = new CornerRadius(h / 2), Background = W(.11), HorizontalAlignment = HorizontalAlignment.Left };
        var text = new Grid();
        text.SizeChanged += (_, e) => { if (text.Children.Count == 0 && e.NewSize.Width > 0) text.Children.Add(bar(Math.Max(60, e.NewSize.Width * widths[i % widths.Length]), 10)); };
        var col = V(8, bar(70 + (i * 37) % 60, 10), text);
        col.VerticalAlignment = VerticalAlignment.Center;
        var g = new Grid { Padding = Th(16, 8, 24, 8), ColumnSpacing = 14 }.Cols(avatar.ToString(System.Globalization.CultureInfo.InvariantCulture), "*").Add(
            new Microsoft.UI.Xaml.Shapes.Ellipse { Width = avatar, Height = avatar, Fill = W(.11) }.At(0, 0), col.At(0, 1));
        Ui.Motion.Pulse(g, i * 120);
        return g;
    }

    public static Border Badge(int n, Brush? bg = null) => new()
    {
        Background = bg ?? Theme.Red, CornerRadius = new CornerRadius(9), MinWidth = 18, Height = 18, Padding = Th(5, 0),
        Child = T(n > 99 ? "99+" : n.ToString(CultureInfo.InvariantCulture), 10.5, FontWeights.Bold, U.B("#ffffff")).With(t => t.HorizontalAlignment = HorizontalAlignment.Center),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Mały wykres linii (np. ping): wartości od lewej do prawej, skala 0 … max(wartości, <paramref name="minMax"/>).</summary>
    public static FrameworkElement Sparkline(IReadOnlyList<double> v, double w, double h, Brush stroke, double minMax = 100, bool fill = false)
    {
        var g = new Grid { Width = w, Height = h, IsHitTestVisible = false };
        if (v.Count < 2) { g.Children.Add(new Rectangle { Height = 1.5, Fill = stroke, Opacity = .5, VerticalAlignment = VerticalAlignment.Bottom }); return g; }
        var max = Math.Max(minMax, v.Max() * 1.2);
        var pts = new PointCollection();
        for (var i = 0; i < v.Count; i++) pts.Add(new Windows.Foundation.Point(w * i / (v.Count - 1), h - 1 - (h - 2) * Math.Min(1, v[i] / max)));
        if (fill)
        {
            var area = new PointCollection { new Windows.Foundation.Point(0, h) };
            foreach (var p in pts) area.Add(p);
            area.Add(new Windows.Foundation.Point(w, h));
            g.Children.Add(new Polygon { Points = area, Fill = stroke, Opacity = .18 });
        }
        g.Children.Add(new Polyline { Points = pts, Stroke = stroke, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round });
        return g;
    }

    /// <summary>Kolor pingu: zielony do 80 ms, żółty do 200 ms, potem czerwony.</summary>
    public static Brush PingBrush(double? ms) => ms is null ? Theme.Mu : ms < 80 ? Theme.Green : ms < 200 ? Theme.Yellow : Theme.Red;

    public static Rectangle HLine(double opacity = .07) => new() { Height = 1, Fill = U.W(opacity), HorizontalAlignment = HorizontalAlignment.Stretch };

    public static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollMode = ScrollMode.Enabled, HorizontalScrollMode = ScrollMode.Disabled,
    };

    /// <summary>Poziome przewijanie (rząd przycisków, który może nie zmieścić się w wąskim panelu).</summary>
    public static ScrollViewer Scroll2(UIElement content) => new()
    {
        Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled,
    };

    public static void Tip(this FrameworkElement e, string text)
    {
        ToolTipService.SetToolTip(e, text);
        if (string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(e))) Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e, text);
    }

    public static void Hand(this UIElement e) => e.With(_ => { });

    /// <summary>
    /// Znacznik „pobrane z internetu” (Mark-of-the-Web) przy zapisanym pliku: Office otworzy go w Widoku chronionym,
    /// a Windows SmartScreen sprawdzi program przed uruchomieniem — jak przy pobieraniu w przeglądarce.
    /// </summary>
    public static void MarkFromInternet(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch { }
    }

    /// <summary>Tekst do pokazania w dymku błędu / informacji na dole okna.</summary>
    public static FontWeight Semi => FontWeights.SemiBold;
    public static FontWeight Bold => FontWeights.Bold;
}

/// <summary>Obrazki z sieci: wspólne BitmapImage dla tych samych adresów (awatary pojawiają się wiele razy).</summary>
public static class Images
{
    static readonly Dictionary<string, BitmapImage> _cache = [];
    static readonly LinkedList<string> _order = new();
    /// <summary>Nieudane pobrania: nowa próba najwcześniej po 3 minutach (404 nie może kręcić zapytań przy każdym odświeżeniu).</summary>
    static readonly Dictionary<string, long> _failedAt = [];

    static readonly Dictionary<string, Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap> _blur = [];

    /// <summary>Rozmyty podgląd z BlurHash (mały obrazek, rozciągany — rozmycie wychodzi samo). Null przy złym napisie.</summary>
    public static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap? Blur(string? hash, double aspect)
    {
        if (!GibCord.Core.BlurHash.IsValid(hash)) return null;
        int w = 32, h = (int)Math.Clamp(Math.Round(32 / Math.Max(.1, aspect)), 8, 32);
        var key = hash + "|" + h;
        if (_blur.TryGetValue(key, out var hit)) return hit;
        try
        {
            if (GibCord.Core.BlurHash.Decode(hash!, w, h) is not { } px) return null;
            var wb = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(w, h);
            using (var s = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsStream(wb.PixelBuffer)) s.Write(px, 0, px.Length);
            wb.Invalidate();
            if (_blur.Count > 300) _blur.Clear();
            _blur[key] = wb;
            return wb;
        }
        catch { return null; }
    }

    /// <summary>Czy obraz jest już wczytany (wtedy bez przenikania) albo się nie udał (wtedy też pokazujemy od razu).</summary>
    public static bool Ready(BitmapImage? b) => b is null || b.PixelWidth > 0 || _failedAt.Keys.Any(k => _cache.TryGetValue(k, out var x) && ReferenceEquals(x, b));

    public static BitmapImage? Get(Uri? uri, int decodeWidth = 0)
    {
        if (uri is null) return null;
        var key = uri.AbsoluteUri + "|" + decodeWidth;
        if (_cache.TryGetValue(key, out var b))
        {
            // poprzednio się nie udało (np. start przed Wi-Fi) — po 3 minutach próbujemy jeszcze raz
            if (!_failedAt.TryGetValue(key, out var t) || Environment.TickCount64 - t < 180_000) return b;
            _failedAt.Remove(key);
            _cache.Remove(key);
            _order.Remove(key);
        }
        b = new BitmapImage { UriSource = uri };
        if (decodeWidth > 0) b.DecodePixelWidth = decodeWidth;
        // nieudane pobranie (np. autostart przed Wi-Fi) nie może zostać w pamięci do końca sesji
        b.ImageFailed += (_, _) =>
        {
            if (_failedAt.Count > 500) _failedAt.Clear();
            _failedAt[key] = Environment.TickCount64;
        };
        _cache[key] = b;
        _order.AddLast(key);
        if (_order.Count > 600) { _cache.Remove(_order.First!.Value); _order.RemoveFirst(); }
        return b;
    }
}

/// <summary>Elementy w rzędach, zawijane do następnej linii (reakcje, kafelki).</summary>
public sealed class WrapPanel : Panel
{
    public double Spacing { get; set; } = 6;
    /// <summary>Zajmij całą dostępną szerokość (kafelki na stronie) — bez tego panel dopasowany do lewej mógł dostać szerokość sprzed wczytania danych i ułożyć wszystko w jedną kolumnę.</summary>
    public bool Fill { get; set; }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available)
    {
        double x = 0, y = 0, line = 0, maxW = 0;
        foreach (var c in Children)
        {
            c.Measure(new Windows.Foundation.Size(available.Width, double.PositiveInfinity));
            var d = c.DesiredSize;
            if (x > 0 && x + d.Width > available.Width) { y += line + Spacing; x = 0; line = 0; }
            x += d.Width + Spacing;
            line = Math.Max(line, d.Height);
            maxW = Math.Max(maxW, x - Spacing);
        }
        return new Windows.Foundation.Size(double.IsInfinity(available.Width) ? maxW : Fill ? available.Width : Math.Min(maxW, available.Width), y + line);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final)
    {
        double x = 0, y = 0, line = 0;
        foreach (var c in Children)
        {
            var d = c.DesiredSize;
            if (x > 0 && x + d.Width > final.Width) { y += line + Spacing; x = 0; line = 0; }
            c.Arrange(new Windows.Foundation.Rect(x, y, d.Width, d.Height));
            x += d.Width + Spacing;
            line = Math.Max(line, d.Height);
        }
        return final;
    }
}
