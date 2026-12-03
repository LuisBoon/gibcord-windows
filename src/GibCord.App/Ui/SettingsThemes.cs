using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace GibCord.App.Ui;

/// <summary>6.9.1 (5C): ustawienia → Aplikacja: 20 gotowych motywów, własny z dwóch kolorów i ikona aplikacji. Wybór zapisuje się na koncie.</summary>
public sealed partial class SettingsPage
{
    /// <summary>Zapis na koncie, dopiero potem zmiana tutaj — bez zapisu motyw wróciłby po ponownym połączeniu.</summary>
    async void PickTheme(string id, CustomTheme? custom = null)
    {
        try
        {
            var patch = new Dictionary<string, object?> { ["theme"] = id };
            if (id == Themes.Custom) { custom ??= Theme.Custom; patch["customTheme"] = new { ac = custom.Ac, bg = custom.Bg }; }
            await _sh.C.PatchSettings(patch);
        }
        catch (Exception ex) { Err(ex); return; }
        _sh.W.ApplyTheme(id, custom);
    }

    Border ThemesCard(FrameworkElement? glass)
    {
        var tiles = new WrapPanel { Spacing = 8 };
        Border Tile(string id, string name, string tip, Brush picture, UIElement? mark)
        {
            var on = Theme.Name == id;
            var pic = new Border { Width = 92, Height = 46, CornerRadius = new CornerRadius(9), Background = picture, Child = mark, BorderBrush = Theme.Line, BorderThickness = U.Th(1) };
            var t = new Border
            {
                Child = U.V(5, pic, U.T(name, 12, on ? U.Bold : U.Semi, on ? Theme.Fg : Theme.Mu).With(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.MaxWidth = 92; })),
                Padding = U.Th(6, 6, 6, 7), CornerRadius = new CornerRadius(12), BorderBrush = on ? Theme.Accent : U.W(.08), BorderThickness = U.Th(2), Background = U.W(on ? .07 : .03),
            };
            t.Tip(tip);
            Motion.Pressable(t, .96f);
            tiles.Children.Add(t);
            return t;
        }
        static Brush Split(string bg, string a, string? b)
        {
            // tło motywu i po skosie jego akcent (dwa kolory, gdy motyw ma przejście)
            var g = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
            void S(double at, string c) => g.GradientStops.Add(new GradientStop { Offset = at, Color = U.C(c) });
            S(0, bg); S(.58, bg); S(.58, a); S(1, b ?? a);
            return g;
        }
        // serwer sprzed 6.9.1 (i strona z nim): tylko cztery dotychczasowe motywy, jak było
        foreach (var t in _sh.C.ThemesReady ? Themes.All : [.. Themes.All.Where(t => t.Id is "glass" or "midnight" or "forest" or "cherry")])
        {
            var id = t.Id;
            Tile(id, t.Name, t.Desc.Length > 0 ? $"{t.Name} — {t.Desc}" : t.Name, Split(t.Bg, t.Ac, t.Ac2), null).Tapped += (_, _) => PickTheme(id);
        }
        var editor = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var cus = Theme.Custom;
        if (_sh.C.ThemesReady) Tile(Themes.Custom, "Własny", "Dwa Twoje kolory, reszta dobiera się sama", Split(cus.Bg, cus.Ac, null), U.I("", 18, ProfileLook.IsLight(cus.Bg, cus.Bg) ? U.B("#16121f") : U.B("#ffffff")).With(i => i.HorizontalAlignment = HorizontalAlignment.Center))
            .Tapped += (_, _) => DrawEditor();

        void DrawEditor()
        {
            var (ac, bg) = (Theme.Custom.Ac, Theme.Custom.Bg);
            var preview = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            void Preview() => preview.Content = ThemePreview(Themes.Of(Themes.Custom, new(ac, bg)));
            Preview();
            var cols = new Grid { ColumnSpacing = 16 }.Cols("auto", "auto", "*").Add(
                U.V(5, U.T("Akcent", 12, U.Semi, Theme.Mu), ColorButton.Make(ac, "Kolor akcentu", h => { ac = h; PickTheme(Themes.Custom, new(ac, bg)); }, h => { ac = h; Preview(); })).At(0, 0),
                U.V(5, U.T("Tło", 12, U.Semi, Theme.Mu), ColorButton.Make(bg, "Kolor tła", h => { bg = h; PickTheme(Themes.Custom, new(ac, bg)); }, h => { bg = h; Preview(); })).At(0, 1),
                preview.At(0, 2));
            editor.Content = U.Box(U.V(10, cols,
                U.T("Resztę kolorów dobierzemy sami, żeby każdy tekst był czytelny. Jasne tło daje jasny motyw.", 11.5, null, Theme.Mu2, wrap: true),
                Theme.Name == Themes.Custom ? null : U.Ghost("Użyj własnego motywu", () => PickTheme(Themes.Custom, new(ac, bg)), 32).With(b => b.HorizontalAlignment = HorizontalAlignment.Left)), U.W(.04), 12, U.Th(14, 12));
        }
        if (Theme.Name == Themes.Custom || GibCord.App.Options.View == "motywy") DrawEditor();
        return Card(Label("Motyw"), tiles, editor, U.T("Motyw zapisuje się na koncie — strona i telefon też go dostaną.", 11.5, null, Theme.Mu2, wrap: true), glass);
    }

    /// <summary>Kawałek czatu w kolorach motywu — z samych liczb, bez przełączania aplikacji.</summary>
    static FrameworkElement ThemePreview(Palette p)
    {
        Brush B(string h) => U.B(h);
        var av = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Background = B(p.Accent), Child = U.T("J", 14, U.Bold, B(p.OnAccent)).With(t => t.HorizontalAlignment = HorizontalAlignment.Center) };
        var btn = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = U.Th(12, 6), VerticalAlignment = VerticalAlignment.Center, Child = U.T("Przycisk", 12.5, U.Bold, B(p.OnAccent)),
            Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop { Color = U.C(p.G1), Offset = 0 }, new GradientStop { Color = U.C(p.G2), Offset = 1 } }, 45),
        };
        return new Border
        {
            CornerRadius = new CornerRadius(12), Padding = U.Th(12, 10), BorderBrush = Theme.Line, BorderThickness = U.Th(1),
            Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop { Color = U.C(p.B1), Offset = 0 }, new GradientStop { Color = U.C(p.Base), Offset = .5 }, new GradientStop { Color = U.C(p.B2), Offset = 1 } }, 0),
            Child = new Grid { ColumnSpacing = 10 }.Cols("auto", "*", "auto").Add(av.At(0, 0), U.V(0, U.T("Jan", 14, U.Bold, B(p.Accent)), U.T("tak wygląda czat", 12.5, null, B(p.Ink))).At(0, 1), btn.At(0, 2)),
        };
    }

    Border IconsCard()
    {
        var row = new WrapPanel { Spacing = 10 };
        foreach (var (id, name) in Themes.Icons)
        {
            var on = AppIcon.Id == id;
            var img = new Image { Source = new BitmapImage(AppIcon.Picture(id)) { DecodePixelWidth = 96 }, Width = 48, Height = 48 };
            var b = new Button
            {
                Content = img, Width = 62, Height = 62, Padding = U.Th(0), CornerRadius = new CornerRadius(16), Background = U.W(on ? .1 : .04),
                BorderBrush = on ? Theme.Accent : Theme.Transparent, BorderThickness = U.Th(2),
            };
            b.Tip(name + (on ? " (wybrana)" : ""));
            var key = id;
            b.Click += async (_, _) =>
            {
                if (AppIcon.Id == key) return;
                try { await _sh.C.PatchSettings(new() { ["appIcon"] = key }); } catch (Exception ex) { Err(ex); return; }
                AppIcon.Set(_sh.W, key);
                if (_section == "app") { var y = _sv.VerticalOffset; Draw(); _sv.UpdateLayout(); _sv.ChangeView(null, y, null, true); }
            };
            row.Children.Add(Motion.Pressable(b, .94f));
        }
        return Card(Label("Ikona GibCorda"), row, U.T("W oknie, na pasku zadań i przy zegarze; na stronie w karcie przeglądarki. Skróty na pulpicie zostają z ikoną domyślną.", 11.5, null, Theme.Mu2, wrap: true));
    }
}
