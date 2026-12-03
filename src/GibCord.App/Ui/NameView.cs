using GibCord.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI.Text;

namespace GibCord.App.Ui;

/// <summary>
/// 6.9.1 (2C): nick ze stylem — czcionka, jeden albo dwa kolory, efekt (połysk, neon, tęcza). Rysowany w czacie, na liście osób, na karcie profilu i na kafelku
/// rozmowy; wzmianki i powiadomienia zostają bez stylu. Kolory dopasowuje do tła <see cref="NamePaint"/> (tylko przy rysowaniu).
/// Bez stylu zwraca dokładnie to, co było wcześniej: zwykły napis w kolorze roli albo osoby.
/// </summary>
static class NameView
{
    /// <summary>Podpis na ciemnym pasku nad obrazem z kamery (kafelek rozmowy).</summary>
    static readonly Rgb[] OverVideo = [new(0, 0, 0), new(70, 70, 76)];
    public static IReadOnlyList<Rgb> VideoSurf => Theme.Light ? Theme.P.Surf : OverVideo;

    static readonly Dictionary<string, NamePaint?> _paints = [];
    /// <summary>Dopasowanie kolorów do tła liczy się raz na styl i motyw — lista 200 osób nie liczy tego od nowa przy każdym odświeżeniu.</summary>
    static NamePaint? Paint(NameStyle st, string baseHex, IReadOnlyList<Rgb>? surf)
    {
        var where = surf is null || ReferenceEquals(surf, Theme.P.Surf) ? Theme.P.Id + Theme.P.Base + Theme.P.Accent : ReferenceEquals(surf, OverVideo) ? "obraz" : string.Join(",", surf);
        var key = $"{st.Fx}|{string.Join(",", st.Colors ?? [])}|{st.Font == "default"}|{baseHex}|{where}";
        if (_paints.TryGetValue(key, out var hit)) return hit;
        if (_paints.Count > 500) _paints.Clear();
        NamePaint? p;
        try { p = NamePaint.Of(st, baseHex, surf ?? Theme.P.Surf); }
        catch (Exception ex) { App.Log("Styl nicku: " + ex.Message); p = null; }
        return _paints[key] = p;
    }

    static readonly Dictionary<string, (Brush Halo, Brush Copy)> _glows = [];
    /// <summary>Pędzle poświaty wspólne dla nicków w tym samym kolorze — długa lista osób z neonem nie tworzy setek pędzli.</summary>
    static (Brush Halo, Brush Copy) Glow(string hex)
    {
        var key = hex + (Theme.Light ? "j" : "c");
        if (_glows.TryGetValue(key, out var hit)) return hit;
        if (_glows.Count > 100) _glows.Clear();
        var c = U.C(hex);
        var strength = Theme.Light ? .2 : .36;
        Windows.UI.Color A(double a) => Windows.UI.Color.FromArgb((byte)(a * 255), c.R, c.G, c.B);
        var halo = new RadialGradientBrush { GradientStops = { new GradientStop { Color = A(strength), Offset = 0 }, new GradientStop { Color = A(strength * .55), Offset = .55 }, new GradientStop { Color = A(0), Offset = 1 } } };
        return _glows[key] = (halo, new SolidColorBrush(A(Theme.Light ? .25 : .5)));
    }

    /// <param name="plain">Kolor nicku bez stylu (domyślnie kolor roli albo osoby, dopasowany do motywu).</param>
    /// <param name="surf">Na czym leży nick (domyślnie powierzchnie motywu).</param>
    public static FrameworkElement Of(Store s, long uid, Server? srv, string text, double size, FontWeight weight, Brush? plain = null, IReadOnlyList<Rgb>? surf = null) =>
        Make(text, size, weight, s.NameStyleOf(uid, srv), s.NameColor(uid, srv), plain, surf);

    public static FrameworkElement Make(string text, double size, FontWeight weight, NameStyle? st, string baseHex, Brush? plain = null, IReadOnlyList<Rgb>? surf = null)
    {
        plain ??= Theme.Readable(baseHex);
        if (st is null || st.IsPlain) return U.T(text, size, weight, plain);
        var (family, fw, k) = st.Font == "default" ? (Theme.Font, weight, 1.0) : Theme.NameFont(st.Font);
        TextBlock Text(Brush fg)
        {
            var t = U.T(text, size * k, fw, fg);
            t.FontFamily = family;
            // ta sama wysokość wiersza dla każdej czcionki — styl nicku nie zmienia wysokości wiadomości
            if (st.Font != "default") { t.LineHeight = Math.Round(size * 1.28); t.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; }
            return t;
        }
        var p = Paint(st, baseHex, surf);
        if (p is null) return Text(plain);
        if (p.Stops.Count == 1 && p.Glow is null) return Text(U.B(p.Stops[0].Hex));
        // przesuwany gradient powtarza się (pierwszy i ostatni kolor są takie same), więc pełny obrót kończy się dokładnie tam, gdzie zaczął
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(NameShine.Span(p.Anim), 0), SpreadMethod = p.Anim == "none" ? GradientSpreadMethod.Pad : GradientSpreadMethod.Repeat };
        foreach (var (at, hex) in p.Stops) brush.GradientStops.Add(new GradientStop { Offset = at, Color = U.C(hex) });
        var main = Text(p.Stops.Count == 1 ? U.B(p.Stops[0].Hex) : brush);
        if (p.Anim != "none") NameShine.Attach(main, brush, p.Anim);
        if (p.Glow is null) return main;
        // neon: nieruchoma poświata — miękka plama pod nickiem i dwie kopie napisu o pół piksela obok (nic się nie animuje i nic nie przesuwa układu)
        var (haloBrush, copyBrush) = Glow(p.Glow);
        var halo = new Rectangle { Margin = U.Th(-12, -6, -12, -6), IsHitTestVisible = false, Fill = haloBrush };
        var g = new Grid { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Background = Theme.Transparent };
        g.Children.Add(halo);
        foreach (var dx in new[] { -.7f, .7f })
        {
            var copy = Text(copyBrush);
            copy.IsHitTestVisible = false;
            copy.Translation = new System.Numerics.Vector3(dx, 0, 0);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(copy, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            g.Children.Add(copy);
        }
        g.Children.Add(main);
        return g;
    }
}

/// <summary>
/// 6.9.1: ruch nicków z efektem połysku i tęczy. Jeden wspólny zegar dla całej aplikacji zamiast animacji przy każdym nicku:
/// • ruszają się tylko nicki widoczne na ekranie (najwyżej 16 naraz), reszta stoi;
/// • co 7 s krótki ruch po ok. 12 klatek na sekundę, potem przerwa bez żadnej pracy;
/// • zegar w ogóle stoi, gdy nie ma widocznego nicku z efektem, okno nie jest na wierzchu, grasz albo włączone jest „Mniej ruchu”.
/// Zmienia się tylko pędzel napisu — układ strony nigdy.
/// </summary>
static class NameShine
{
    sealed class Item { public required LinearGradientBrush Brush; public required string Anim; public bool Visible; }

    const int MaxMoving = 16, TickMs = 80, CycleMs = 7000;
    static readonly List<Item> Items = [];
    static DispatcherQueueTimer? _timer;
    static long _start;
    static bool _active = true, _hooked;

    /// <summary>Szerokość gradientu w szerokościach napisu (połysk: widać trzecią część, tęcza: prawie cała).</summary>
    public static double Span(string anim) => anim switch { "polysk" => 3, "tecza" => 1.3, _ => 1 };
    static double MoveMs(string anim) => anim == "polysk" ? 1500 : 3000;

    /// <summary>Okno na wierzchu / w tle (woła okno główne).</summary>
    public static void WindowActive(bool on) { _active = on; if (on) Wake(); }

    public static void Attach(FrameworkElement el, LinearGradientBrush brush, string anim)
    {
        Item? it = null;
        void OnViewport(FrameworkElement s, EffectiveViewportChangedEventArgs a)
        {
            if (it is null) return;
            var v = a.EffectiveViewport;
            var vis = v.Width > 0 && v.Height > 0 && v.X < s.ActualWidth && v.X + v.Width > 0 && v.Y < s.ActualHeight && v.Y + v.Height > 0;
            if (vis == it.Visible) return;
            it.Visible = vis;
            if (vis) Wake(); else Rest(it);
        }
        el.Loaded += (_, _) =>
        {
            if (it is not null) return;
            it = new Item { Brush = brush, Anim = anim, Visible = true }; // pierwsze zdarzenie z położeniem przyjdzie po ułożeniu strony i poprawi
            Items.Add(it);
            el.EffectiveViewportChanged += OnViewport;
            Wake();
        };
        el.Unloaded += (_, _) =>
        {
            if (it is null || el.IsLoaded) return; // przepięcie do innego widoku: „Unloaded” potrafi przyjść już po nowym „Loaded”
            el.EffectiveViewportChanged -= OnViewport;
            Rest(it);
            Items.Remove(it);
            it = null;
        };
    }

    static void Rest(Item i) => Shift(i, 0);
    static void Shift(Item i, double turn)
    {
        var w = Span(i.Anim);
        i.Brush.StartPoint = new(-w * turn, 0);
        i.Brush.EndPoint = new(w - w * turn, 0);
    }

    static bool CanMove => _active && Motion.On && !Saver.Quiet;

    static void Wake()
    {
        if (!_hooked) { _hooked = true; Saver.Changed += Wake; }
        if (_timer is { IsRunning: true } || !CanMove || !Items.Exists(i => i.Visible)) return;
        if (DispatcherQueue.GetForCurrentThread() is not { } dq) return;
        if (_timer is null) { _timer = dq.CreateTimer(); _timer.IsRepeating = false; _timer.Tick += (_, _) => Tick(); }
        _start = Environment.TickCount64;
        Next(1200); // chwila spokoju po otwarciu kanału albo powrocie do okna
        _start += 1200;
    }

    static void Next(double ms) { _timer!.Interval = TimeSpan.FromMilliseconds(Math.Max(TickMs, ms)); _timer.Start(); }

    static void Tick()
    {
        try
        {
            var any = false;
            var moving = false;
            var t = Environment.TickCount64 - _start;
            if (!CanMove) { foreach (var i in Items) if (i.Visible) Rest(i); return; } // zegar zostaje zatrzymany; ruszy z Wake()
            var n = 0;
            foreach (var i in Items)
            {
                if (!i.Visible) continue;
                any = true;
                if (++n > MaxMoving) break;
                var ms = MoveMs(i.Anim);
                if (t >= ms) { Rest(i); continue; }
                moving = true;
                var k = Math.Max(0, t / ms);
                Shift(i, k * k * (3 - 2 * k)); // łagodny start i koniec
            }
            if (!any) return;
            if (moving) { Next(TickMs); return; }
            _start += CycleMs;
            Next(_start - Environment.TickCount64);
        }
        catch (Exception ex) { App.Log("Połysk nicków: " + ex.Message); } // bez kolejnego kroku — zegar stoi
    }
}

/// <summary>Wybór stylu nicku (profil ogólny i profil na serwerze): czcionka, kolory, efekt i podgląd.</summary>
static class NameStyleEditor
{
    /// <param name="inherit">Profil na serwerze: dochodzi „Jak w ogólnym” (null); styl z samymi domyślnymi znaczy wtedy „tutaj zwykły nick”.</param>
    public static FrameworkElement Build(NameStyle? value, bool inherit, Func<string> name, Func<string> baseHex, Action<NameStyle?> change, out Action redraw)
    {
        var v = value;
        var keep = new List<string>(value?.Colors is { Count: > 0 } c0 ? c0 : [NameStyle.Presets[0].A]);
        if (keep.Count < 2) keep.Add(NameStyle.Presets[0].B);
        var host = new StackPanel { Spacing = 10 };
        NameStyle Cur() => v ?? new NameStyle();
        void Set(NameStyle n)
        {
            v = !inherit && n.IsPlain ? null : n;
            if (n.Colors is { Count: > 0 } cs) for (var i = 0; i < cs.Count; i++) keep[i] = cs[i];
            change(v);
            Draw();
        }
        static TextBlock Head(string t) => U.T(t, 12, U.Semi, Theme.Mu);
        ChipField Chip(object content, bool on, Action click)
        {
            var b = new ChipField { Content = content, IsChecked = on };
            b.Click += (_, _) => click();
            return b;
        }
        void Draw()
        {
            host.Children.Clear();
            var c = Cur();
            if (inherit)
                host.Add(new WrapPanel { Spacing = 6 }.Add(
                    Chip("Jak w ogólnym", v is null, () => { v = null; change(null); Draw(); }),
                    Chip("Osobny tutaj", v is not null, () => { if (v is null) Set(new NameStyle()); else Draw(); })));
            if (inherit && v is null) return;
            // podgląd na kawałku czatu
            var n = name();
            var letter = new Avatar(36).SetRaw(n, baseHex(), null, null);
            host.Add(new Border
            {
                CornerRadius = new CornerRadius(12), BorderBrush = Theme.Line, BorderThickness = U.Th(1), Padding = U.Th(12, 10), Background = U.B(Theme.P.Surface),
                Child = U.H(10, letter, U.V(1, NameView.Make(n, 15, U.Bold, c, baseHex()), U.T("Gramy o 20?", 13.5))),
            });
            var fonts = new WrapPanel { Spacing = 6 };
            foreach (var (id, label) in NameStyle.Fonts)
            {
                var (ff, fw, k) = Theme.NameFont(id);
                var t = U.T(label, 13 * k, id == "default" ? U.Semi : fw);
                t.FontFamily = ff;
                fonts.Children.Add(Chip(t, c.Font == id, () => Set(c with { Font = id })));
            }
            host.Add(U.V(5, Head("Czcionka"), fonts));

            var count = c.Colors?.Count ?? 0;
            var kinds = new WrapPanel { Spacing = 6 }.Add(
                Chip("Jak dotąd", count == 0, () => Set(c with { Colors = null })),
                Chip("Jeden kolor", count == 1, () => Set(c with { Colors = [keep[0]] })),
                Chip("Dwa kolory", count == 2, () => Set(c with { Colors = [keep[0], keep[1]] })));
            var box = U.V(8, Head("Kolor"), kinds);
            if (count > 0)
            {
                var row = new WrapPanel { Spacing = 8 };
                for (var i = 0; i < count; i++)
                {
                    var idx = i;
                    row.Children.Add(ColorButton.Make(c.Colors![i], count == 1 ? "Kolor nicku" : i == 0 ? "Pierwszy kolor" : "Drugi kolor", hex =>
                    {
                        var list = c.Colors!.ToList();
                        list[idx] = hex;
                        Set(c with { Colors = list });
                    }));
                }
                foreach (var (a, b) in NameStyle.Presets)
                {
                    var pre = new Border
                    {
                        Width = 32, Height = 32, CornerRadius = new CornerRadius(16), BorderBrush = U.W(.2), BorderThickness = U.Th(1),
                        Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop { Color = U.C(a), Offset = 0 }, new GradientStop { Color = U.C(b), Offset = 1 } }, 0),
                    };
                    pre.Tip("Gotowe kolory");
                    pre.Tapped += (_, _) => Set(c with { Colors = count == 1 ? [a] : [a, b] });
                    Motion.Pressable(pre, .92f);
                    row.Children.Add(pre);
                }
                box.Add(row);
            }
            host.Add(box);

            var fx = new WrapPanel { Spacing = 6 };
            foreach (var (id, label) in NameStyle.Effects)
                fx.Children.Add(Chip(id == "none" ? label : NameView.Make(label, 13, U.Semi, new NameStyle("default", c.Colors, id), baseHex()), c.Fx == id, () => Set(c with { Fx = id })));
            host.Add(U.V(5, Head("Efekt"), fx));
        }
        Draw();
        redraw = Draw;
        return host;
    }
}

/// <summary>Kolorowy przycisk z okienkiem wyboru koloru (zmiana po zamknięciu okienka).</summary>
static class ColorButton
{
    public static Button Make(string hex, string tip, Action<string> picked, Action<string>? live = null)
    {
        var b = new Button { Width = 44, Height = 32, CornerRadius = new CornerRadius(8), Background = U.B(hex), BorderBrush = U.W(.25), BorderThickness = U.Th(1) };
        b.Resources["ButtonBackgroundPointerOver"] = U.B(hex);
        b.Resources["ButtonBackgroundPressed"] = U.B(hex);
        b.Tip(tip);
        var picker = new ColorPicker { Color = U.C(hex), IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false, IsHexInputVisible = true, Width = 300 };
        string Now() { var c = picker.Color; return $"#{c.R:x2}{c.G:x2}{c.B:x2}"; }
        if (live is not null) picker.ColorChanged += (_, _) => live(Now());
        var fly = new Flyout { Content = picker };
        fly.Closed += (_, _) => { if (!string.Equals(Now(), hex, StringComparison.OrdinalIgnoreCase)) picked(Now()); };
        b.Flyout = fly;
        return b;
    }
}
