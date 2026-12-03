using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace GibCord.App.Ui;

/// <summary>Obrazek na cały ekran: przybliżanie kółkiem (Ctrl+kółko albo gest), zapis na dysk, kopiowanie, otwarcie w przeglądarce. Esc zamyka.</summary>
public static class Lightbox
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <param name="from">Miniatura w czacie — zdjęcie wylatuje z niej na pełny ekran i do niej wraca przy zamykaniu.</param>
    public static void Show(Shell sh, Uri url, string name, FrameworkElement? from = null)
    {
        var img = new Image { Source = Images.Get(url), Stretch = Stretch.Uniform, MaxWidth = 1600, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var zoom = new ScrollViewer
        {
            Content = img, ZoomMode = ZoomMode.Enabled, MinZoomFactor = 1, MaxZoomFactor = 8,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        // przy powiększeniu 1 obraz ma się mieścić w oknie (ScrollViewer sam w sobie nie ogranicza zawartości)
        zoom.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
            img.MaxWidth = Math.Min(1600, e.NewSize.Width);
            img.MaxHeight = e.NewSize.Height;
        };
        img.DoubleTapped += (_, e) => { zoom.ChangeView(null, null, zoom.ZoomFactor > 1.1f ? 1 : 2.5f); e.Handled = true; };
        var save = U.Ghost("Zapisz…", async () =>
        {
            try
            {
                var ext = Path.GetExtension(name);
                if (string.IsNullOrEmpty(ext)) ext = Path.GetExtension(url.AbsolutePath);
                // tylko rozszerzenia obrazów (nazwa pochodzi od nadawcy — np. „zdjęcie.scr” nie może podpowiedzieć programu)
                if (ext.ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".avif")) ext = ".png";
                var f = await FileBrowser.SaveFile(sh.XamlRoot, Path.GetFileNameWithoutExtension(name) + ext, ext, FileBrowser.Place.Pictures);
                if (f is null) return;
                var bytes = await Http.GetByteArrayAsync(url);
                await File.WriteAllBytesAsync(f, bytes);
                U.MarkFromInternet(f);
                sh.Info("Zapisano: " + Path.GetFileName(f));
            }
            catch (Exception ex) { sh.Info("Nie udało się zapisać: " + ex.Message, true); }
        });
        var copy = U.Ghost("Kopiuj obraz", async () =>
        {
            try
            {
                var bytes = await Http.GetByteArrayAsync(url);
                var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await ms.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
                ms.Seek(0);
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(ms));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                sh.Info("Obraz skopiowany");
            }
            catch (Exception ex) { sh.Info("Nie udało się skopiować: " + ex.Message, true); }
        });
        var open = U.Ghost("Otwórz w przeglądarce", () => _ = Launcher.LaunchUriAsync(url));
        var close = U.Ghost("Zamknij (Esc)", sh.CloseOverlay);
        var g = new Grid { Padding = U.Th(40, 0, 40, 30), MaxHeight = 900 }.Rows("*", "auto").Add(
            zoom.At(0),
            U.V(4, U.H(10, U.T(name, 13, U.Semi, Theme.Mu), save, copy, open, close).With(p => p.HorizontalAlignment = HorizontalAlignment.Center),
                U.T("Kółko myszy z Ctrl albo podwójne kliknięcie — przybliżenie", 11, null, Theme.Mu2).With(t => t.HorizontalAlignment = HorizontalAlignment.Center)).With(p => p.Margin = U.Th(0, 12, 0, 0)).At(1));
        // przelot z miniatury: ScrollViewer z obrazem startuje w miejscu i rozmiarze miniatury, potem sprężyście na swoje miejsce
        Func<Task>? back = null;
        if (from is not null && from.XamlRoot is not null && Motion.On)
        {
            zoom.Opacity = 0;
            var flown = false;
            System.Numerics.Vector3 center = default, t = default;
            float s = 1;
            void Fly()
            {
                if (flown) return;
                flown = true;
                try
                {
                    var fr = from.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, from.ActualWidth, from.ActualHeight));
                    var ir = img.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, img.ActualWidth, img.ActualHeight));
                    var il = img.TransformToVisual(zoom).TransformPoint(new Windows.Foundation.Point(0, 0));
                    zoom.Opacity = 1;
                    if (from.XamlRoot is null || fr.Width < 2 || ir.Width < 2) { Motion.FadeIn(zoom); return; }
                    s = (float)(fr.Width / ir.Width);
                    t = new System.Numerics.Vector3((float)(fr.X - ir.X), (float)(fr.Y - ir.Y), 0);
                    center = new System.Numerics.Vector3((float)il.X, (float)il.Y, 0);
                    Motion.Fly(zoom, center, t, s, System.Numerics.Vector3.Zero, 1);
                    back = async () =>
                    {
                        if (from.XamlRoot is null) { Motion.FadeOut(zoom, 160); await Task.Delay(170); return; }
                        Motion.Fly(zoom, center, System.Numerics.Vector3.Zero, 1, t, s, .9f);
                        await Task.Delay(230);
                    };
                }
                catch { zoom.Opacity = 1; }
            }
            img.SizeChanged += (_, e) => { if (e.NewSize.Width > 0) sh.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Fly); };
            var fallback = sh.DispatcherQueue.CreateTimer();
            fallback.Interval = TimeSpan.FromMilliseconds(700);
            fallback.IsRepeating = false;
            fallback.Tick += (_, _) => { if (!flown) { flown = true; zoom.Opacity = 1; Motion.FadeIn(zoom); } };
            fallback.Start();
        }
        sh.ShowOverlay(g, () => close.Focus(FocusState.Programmatic), () => back?.Invoke() ?? Task.CompletedTask, pop: from is null);
    }
}

/// <summary>Ctrl+K: wpisz kawałek nazwy kanału, serwera, osoby albo rozmowy i przejdź tam Enterem.</summary>
public sealed class QuickSwitcher : Grid
{
    readonly Shell _sh;
    readonly TextBox _q;
    readonly StackPanel _list = new() { Spacing = 2 };
    List<(string Label, string Sub, Action Go, Func<FrameworkElement> Icon)> _items = [];
    int _sel;

    public QuickSwitcher(Shell sh)
    {
        _sh = sh;
        Width = 560;
        var frame = new Border { CornerRadius = new CornerRadius(16), Background = Theme.Surface, BorderBrush = U.W(.16), BorderThickness = U.Th(1) };
        Children.Add(frame);
        _q = new TextBox { PlaceholderText = "Dokąd idziemy? Kanał, serwer, osoba…", FontSize = 16, BorderThickness = U.Th(0), Padding = U.Th(16, 14), FontFamily = Theme.Font };
        foreach (var k in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" }) _q.Resources[k] = Theme.Transparent;
        _q.TextChanged += (_, _) => { _sel = 0; Search(); };
        _q.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Down) { _sel = Math.Min(_sel + 1, _items.Count - 1); Draw(); e.Handled = true; }
            else if (e.Key == VirtualKey.Up) { _sel = Math.Max(_sel - 1, 0); Draw(); e.Handled = true; }
            else if (e.Key == VirtualKey.Enter && _items.Count > 0) { e.Handled = true; var go = _items[_sel].Go; _sh.CloseOverlay(); go(); }
            else if (e.Key == VirtualKey.Escape) { e.Handled = true; _sh.CloseOverlay(); }
        };
        var foot = U.H(16, U.T("↑ ↓ wybierz", 11, null, Theme.Mu2), U.T("Enter — przejdź", 11, null, Theme.Mu2), U.T("Esc — zamknij", 11, null, Theme.Mu2));
        foot.Margin = U.Th(16, 8, 16, 10);
        frame.Child = new Grid().Rows("auto", "auto", "auto", "auto").Add(_q.At(0), U.HLine(.1).At(1), U.Scroll(_list).With(s => { s.MaxHeight = 380; s.Padding = U.Th(8); }).At(2), foot.At(3));
        Search();
    }

    public void FocusBox() => _q.Loaded += (_, _) => _q.Focus(FocusState.Programmatic);

    static string Fold(string s)
    {
        var n = s.ToLowerInvariant().Replace('ł', 'l').Normalize(System.Text.NormalizationForm.FormD);
        return new string(n.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
    }

    void Search()
    {
        var s = _sh.S;
        var q = Fold(_q.Text.Trim().TrimStart('#', '@'));
        var all = new List<(int Score, (string, string, Action, Func<FrameworkElement>) Item)>();
        int Score(string name) { var f = Fold(name); return q.Length == 0 ? 1 : f.StartsWith(q) ? 3 : f.Contains(q) ? 2 : 0; }
        foreach (var d in s.DmsSorted())
        {
            var dd = d;
            var title = s.DmTitle(d);
            var sc = Score(title);
            if (sc > 0) all.Add((sc + (s.IsUnread(d.Id) ? 2 : 0) + 1, (title, d.IsGroup ? "grupa" : "rozmowa prywatna", () => _sh.Go(0, dd.Id),
                () => d.IsGroup ? new Avatar(24).SetRaw(title, "#b69cff", null, null) : new Avatar(24, true).Set(s, _sh.C.Api, s.DmOther(dd)?.Id ?? 0, null, true))));
        }
        foreach (var srv in s.Servers)
        {
            var sv = srv;
            var ss = Score(srv.Name);
            if (ss > 0 && q.Length > 0) all.Add((ss, (srv.Name, "serwer", () => _sh.Go(sv.Id, 0), () => U.I("", 16))));
            foreach (var c in srv.Channels.Where(c => !c.IsVoice))
            {
                var cc = c;
                var sc = Score(c.Name);
                if (sc > 0) all.Add((sc + (s.IsUnread(c.Id) ? 1 : 0) + (s.MentionsIn(c.Id) > 0 ? 2 : 0), ("#" + c.Name, srv.Name, () => _sh.Go(sv.Id, cc.Id), () => U.T("#", 17, U.Semi, Theme.Mu))));
            }
        }
        if (q.Length > 0)
            foreach (var u in s.Users.Values.Where(u => u.Id != s.Me.Id))
            {
                var uu = u;
                var sc = Math.Max(Score(u.Name), Score(u.Username));
                if (sc > 0 && !s.Dms.Any(d => !d.IsGroup && d.UserIds.Contains(u.Id) && !s.DmHidden(d)))
                    all.Add((sc, (u.Name, "@" + u.Username + " · napisz", () => _sh.OpenDmWith(uu.Id), () => new Avatar(24, true).Set(s, _sh.C.Api, uu.Id, null, true))));
            }
        _items = all.OrderByDescending(x => x.Score).Take(q.Length == 0 ? 8 : 14).Select(x => x.Item).ToList();
        Draw();
    }

    void Draw()
    {
        _list.Children.Clear();
        if (_items.Count == 0) { _list.Children.Add(U.T("Nic nie pasuje. Spróbuj innej nazwy.", 13, null, Theme.Mu).With(t => t.Margin = U.Th(10, 8))); return; }
        if (_q.Text.Length == 0) _list.Children.Add(U.T("OSTATNIE ROZMOWY I KANAŁY", 10.5, U.Bold, Theme.Mu2).With(t => t.Margin = U.Th(10, 4, 0, 4)));
        for (var i = 0; i < _items.Count; i++)
        {
            var (label, sub, go, icon) = _items[i];
            var g = new Grid { Height = 38 }.Cols("34", "auto", "*").Add(icon().At(0, 0), U.T(label, 14, U.Semi).At(0, 1),
                U.T(sub, 12, null, Theme.Mu2).With(t => t.Margin = U.Th(10, 0, 0, 0)).At(0, 2));
            var go2 = go;
            _list.Children.Add(U.Row(g, () => { _sh.CloseOverlay(); go2(); }, i == _sel, 10, U.Th(8, 0), U.Th(0)));
        }
    }
}

/// <summary>Karta profilu po kliknięciu w nazwę albo awatar.</summary>
public static class ProfileCard
{
    public static void Show(Shell sh, long uid, FrameworkElement anchor)
    {
        Flyout? fly = null;
        var card = Build(sh, uid, () => fly?.Hide());
        if (card is null) return;
        fly = new Flyout { Content = card, Placement = FlyoutPlacementMode.RightEdgeAlignedTop };
        fly.FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
        {
            Setters =
            {
                new Setter(Control.PaddingProperty, new Thickness(0)),
                new Setter(Control.BackgroundProperty, Theme.Surface),
                new Setter(Control.CornerRadiusProperty, new CornerRadius(14)),
                new Setter(FrameworkElement.MaxWidthProperty, 340.0),
            },
        };
        fly.ShowAt(anchor);
    }

    static string BadgeName(string b) => b switch
    {
        "early" => "🐣 Pierwsza pięćdziesiątka", "admin" => "👑 Właściciel GibCorda", "owner" => "🏰 Właściciel serwera", "chatty" => "💬 Gaduła",
        "talker" => "🎙️ Gawędziarz", "streamer" => "📺 Nadawca", "social" => "🤝 Towarzyski", "gifs" => "🎞️ GIF-omaniak", _ => "🏅 " + b,
    };

    /// <summary>Prywatna notatka o osobie: zapis po wyjściu z pola (na serwerze, gdy go obsługuje; inaczej na tym komputerze).</summary>
    static Border NoteCard(Shell sh, long uid)
    {
        var cur = sh.S.Notes.GetValueOrDefault(uid) ?? "";
        var box = new TextBox
        {
            Text = cur, PlaceholderText = "Kliknij, żeby dodać notatkę: skąd ją znasz, nick w grze…", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MaxLength = 500, MinHeight = 34, MaxHeight = 140, FontSize = 13, BorderThickness = U.Th(0), Background = Theme.Transparent, Padding = U.Th(0, 4),
        };
        foreach (var k in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            box.Resources[k] = Theme.Transparent;
        var where = U.T(sh.C.NotesSynced ? "" : "zapisana na tym komputerze", 10.5, null, Theme.Mu2);
        where.Visibility = sh.C.NotesSynced ? Visibility.Collapsed : Visibility.Visible;
        box.LostFocus += async (_, _) =>
        {
            var t = box.Text.Trim();
            if (t == cur) return;
            cur = t;
            var err = await sh.C.SetNote(uid, t);
            if (err is not null) sh.Info(err, true);
        };
        var head = U.V(0, U.T("NOTATKA · WIDZISZ TYLKO TY", 10.5, U.Bold, Theme.Mu2), where); // dopisek pod spodem — obok nachodził na tytuł
        return U.Box(U.V(4, head, box), Theme.Card, 12, U.Th(12, 8, 12, 6), Theme.AccentA(.35), 1);
    }

    /// <summary>
    /// Karta profilu. <paramref name="preview"/> — podgląd w ustawieniach (szkic zmian, bez przycisków); <paramref name="fx"/> — odegraj efekt profilu.
    /// 6.4: ramka wokół awatara, kolory karty (gradient z góry c1 → c2, tekst jasny albo ciemny z jasności), efekt i wizytówka.
    /// 6.9.1: na serwerze karta pokazuje profil z tego serwera. <paramref name="at"/> i <paramref name="nick"/> — podgląd profilu na wybranym serwerze.
    /// </summary>
    public static FrameworkElement? Build(Shell sh, long uid, Action close, GibCord.Core.User? preview = null, bool fx = true, Server? at = null, string? nick = null)
    {
        var s = sh.S;
        var srv = at ?? (sh.ServerId > 0 && (preview is null || !sh.C.Feature("serverProfiles")) ? s.ServerById(sh.ServerId) : null); // podgląd „Ogólny” — bez serwera
        var u = preview ?? s.ProfileOf(uid, srv);
        if (u is null) return null;
        var api = sh.C.Api;
        var theme = ProfileLook.ValidTheme(u.ProfileTheme) ? u.ProfileTheme! : null;
        var light = theme is not null && ProfileLook.IsLight(theme[0], theme[1]);
        Brush fg = theme is null ? Theme.Fg : light ? U.B("#16121f") : Theme.OnDark, mu = theme is null ? Theme.Mu : light ? U.Alpha("#16121f", .74) : U.WW(.66), mu2 = theme is null ? Theme.Mu2 : light ? U.Alpha("#16121f", .6) : U.WW(.5);
        // jasny motyw aplikacji, ciemna karta: pola z przyciskami i notatką mają kolory aplikacji, więc dostają własne tło
        var island = theme is not null && Theme.Light && !light;
        Brush boxBg = theme is null ? Theme.Card : light ? U.Alpha("#ffffff", .45) : U.Alpha("#000000", .28);
        var bannerBrush = u.BannerImage is { } bi && api.Abs(bi) is { } bu
            ? (Brush)new ImageBrush { ImageSource = Images.Get(bu, 680), Stretch = Stretch.UniformToFill }
            : u.Banner is { } bc ? U.B(bc) : theme is not null ? U.B(theme[0]) : Theme.AccentGradient();
        var banner = new Border { Height = 96, Background = bannerBrush, CornerRadius = new CornerRadius(14, 14, 0, 0) };
        if (theme is not null && u.BannerImage is null && u.Banner is null) banner.Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop { Color = U.C(theme[0]), Offset = 0 }, new GradientStop { Color = U.C(theme[1]), Offset = 1.6 } }, 90);
        var av = new Avatar(80, true, theme?[0] ?? Theme.RingHex).Set(s, api, uid, srv, true).SetDecor(u.Decor, api);
        av.HorizontalAlignment = HorizontalAlignment.Left;
        av.Margin = U.Th(16, -44, 0, 0);
        var body = U.V(10);
        body.Padding = U.Th(16, 6, 16, 16);
        var shown = nick is { Length: > 0 } ? nick : preview is not null ? u.Name : s.NameOf(uid, srv);
        var nameStyle = preview is not null ? at is { NameStyles: false } ? null : u.NameStyle : s.NameStyleOf(uid, srv);
        // 6.9.1: styl nicku dopasowany do kolorów karty
        var nameRow = U.H(8, NameView.Make(shown, 20, U.Bold, nameStyle, s.NameColor(uid, srv), fg, theme is null ? null : [Rgb.Hex(theme[0]), Rgb.Hex(theme[1])]));
        if (u.Staff) nameRow.Add(U.Box(U.T("Właściciel GibCorda", 10, U.Bold, Theme.OnColor), U.B("#f2a93b"), 6, U.Th(6, 2)));
        body.Add(nameRow);
        var sub = "@" + u.Username + (string.IsNullOrEmpty(u.Pronouns) ? "" : " · " + u.Pronouns);
        body.Add(U.T(sub, 12.5, null, mu).With(t => t.Margin = U.Th(0, -8, 0, 0)));
        if (!string.IsNullOrEmpty(u.CustomStatus)) body.Add(U.T(u.CustomStatus!, 13, null, fg, wrap: true));

        Border Card(string label, UIElement content) => U.Box(U.V(6, U.T(label.ToUpperInvariant(), 10.5, U.Bold, mu2), content), boxBg, 12, U.Th(12, 10));
        if (u.Activity is { Type: "spotify" } a)
        {
            var art = a.Image is { } img && Uri.TryCreate(img, UriKind.Absolute, out var iu) ? new Image { Source = Images.Get(iu, 112), Width = 52, Height = 52 } : null;
            body.Add(Card("Słucha Spotify", U.H(10, art, U.V(1, U.T(a.Title ?? "", 13, U.Bold, fg), U.T(a.ArtistText, 12, null, mu)))));
        }
        if (u.GameName is { } game) body.Add(Card("Gra", U.H(8, U.I("", 16, Theme.Green), U.T(game, 13, U.Bold, fg))));
        if (!string.IsNullOrWhiteSpace(u.Bio)) body.Add(Card("O mnie", U.T(u.Bio!, 13, null, fg, wrap: true)));
        // 6.4: wizytówka — kafelki z GET /api/users/:id (gry z godzinami, klipy tylko z kanałów, które widzę)
        var showcaseHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        body.Add(showcaseHost);
        void FillShowcase(GibCord.Core.User who)
        {
            if (who.Showcase is not { Count: > 0 } tiles) { showcaseHost.Content = null; return; }
            var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 }.Cols("*", "*");
            for (var i = 0; i < tiles.Count; i++)
            {
                var tile = ShowcaseTileView(sh, who, tiles[i], fg, mu, close, preview is not null);
                var wide = tiles.Count == 1 || (tiles.Count == 3 && i == 2) || tiles[i].K == "clip";
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.Add(tile.At(grid.RowDefinitions.Count - 1, 0, colSpan: wide ? 2 : 1));
                if (!wide && i + 1 < tiles.Count && tiles[i + 1].K != "clip" && !(tiles.Count == 3 && i + 1 == 2))
                {
                    i++;
                    grid.Add(ShowcaseTileView(sh, who, tiles[i], fg, mu, close, preview is not null).At(grid.RowDefinitions.Count - 1, 1));
                }
            }
            showcaseHost.Content = Card("Wizytówka", grid);
        }
        if (preview is not null || uid == s.Me.Id) FillShowcase(u);
        if (preview is null && !sh.C.Offline)
            _ = Task.Run(async () =>
            {
                try { var full = await api.GetUser(uid); sh.DispatcherQueue.TryEnqueue(() => FillShowcase(full)); } catch { }
            });
        else if (preview is null && sh.C.Offline) FillShowcase(u);
        var roles = s.RolesOf(srv, uid);
        if (roles.Count > 0)
        {
            var wrap = new WrapPanel { Spacing = 6 };
            foreach (var r in roles)
                wrap.Children.Add(U.Box(U.H(6, new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 9, Height = 9, Fill = U.B(r.Color ?? "#8b8599") }, U.T(r.Name, 12, U.Semi, fg)), theme is null ? U.W(.07) : light ? U.Alpha("#000000", .07) : U.WW(.07), 8, U.Th(8, 3)));
            body.Add(Card("Role", wrap));
        }
        if (u.Birthday is { Length: >= 10 } bd && DateTime.TryParse(bd, out var bday))
            body.Add(Card("Urodziny", U.T((u.BirthdayToday ? "🎂 Dziś! " : "") + bday.ToString("d MMMM", Format.Pl), 13, u.BirthdayToday ? U.Bold : null, fg)));
        var since = new WrapPanel { Spacing = 16 };
        since.Children.Add(U.V(2, U.T("NA GIBCORDZIE OD", 10.5, U.Bold, mu2), U.T(Format.Local(u.CreatedAt).ToString("d MMM yyyy", Format.Pl), 13, null, fg)));
        if (s.MemberOf(srv, uid) is { JoinedAt: > 0 } mem) since.Children.Add(U.V(2, U.T("NA SERWERZE OD", 10.5, U.Bold, mu2), U.T(Format.Local(mem.JoinedAt).ToString("d MMM yyyy", Format.Pl), 13, null, fg)));
        if (s.Friends.GetValueOrDefault(uid) is { Status: "friends", Since: > 0 } fr) since.Children.Add(U.V(2, U.T("ZNAJOMI OD", 10.5, U.Bold, mu2), U.T(Format.Local(fr.Since).ToString("d MMM yyyy", Format.Pl), 13, null, fg)));
        body.Add(U.Box(since, boxBg, 12, U.Th(12, 10)));
        if (preview is null && srv is { Levels: true } && s.MemberOf(srv, uid) is not null && !sh.C.Offline) body.Add(U.Box(Levels.Progress(sh, srv, uid), island ? Theme.Surface : boxBg, 12, U.Th(12, 10)));
        if (u.Badges.Count > 0)
        {
            var badges = new WrapPanel { Spacing = 6 };
            foreach (var b in u.Badges) badges.Children.Add(U.Box(U.T(BadgeName(b), 11.5, U.Semi, fg), theme is null ? U.W(.08) : light ? U.Alpha("#000000", .08) : U.WW(.08), 8, U.Th(8, 3)));
            body.Add(Card("Odznaki", badges));
        }
        if (preview is null && uid != s.Me.Id) body.Add(island ? new Border { Child = NoteCard(sh, uid), Background = Theme.Surface, CornerRadius = new CornerRadius(12) } : NoteCard(sh, uid));
        if (preview is null && uid != s.Me.Id)
        {
            var btns = new Grid { ColumnSpacing = 8 }.Cols("*", "*");
            btns.Add(U.Primary("Wiadomość", () => { close(); sh.OpenDmWith(uid); }, 36).At(0, 0));
            var f = s.Friends.GetValueOrDefault(uid);
            Button? fb = f?.Status switch
            {
                null => U.Ghost("Dodaj do znajomych", async () => { var e = await sh.C.AddFriend(u.Username); sh.Info(e ?? "Wysłano zaproszenie do znajomych", e is not null); close(); }),
                "incoming" => U.Ghost("Przyjmij zaproszenie", async () => { var e = await sh.C.AcceptFriend(uid); if (e is not null) sh.Info(e, true); close(); }),
                "outgoing" => U.Ghost("Zaproszenie wysłane", () => { }).With(b => b.IsEnabled = false),
                _ => null,
            };
            if (fb is not null) btns.Add(fb.With(b => { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.Height = 36; }).At(0, 1));
            else if (s.Blocked.Contains(uid)) btns.Add(U.Ghost("Odblokuj", () => { close(); UserMenu.SetBlocked(sh, uid, false); }).With(b => { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.Height = 36; }).At(0, 1));
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var more = U.IconButton("\uE712", "Więcej", () => { }, 15, 36);
            more.Background = U.W(.1);
            more.Flyout = UserMenu.Build(sh, uid, srv, sh.CurrentChat);
            btns.Add(more.At(0, 2));
            body.Add(island ? new Border { Child = btns, Background = Theme.Surface, CornerRadius = new CornerRadius(14), Padding = U.Th(8) } : btns);
        }
        var layer = ProfileFx.Layer();
        var grid = new Grid { Width = 320 }.Rows("auto", "auto", "auto").Add(banner.At(0), av.At(1), body.At(2), layer.At(0, 0, rowSpan: 3));
        var root = new Border { Child = grid, CornerRadius = new CornerRadius(14) };
        if (theme is not null)
            root.Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop { Color = U.C(theme[0]), Offset = 0 }, new GradientStop { Color = U.C(theme[1]), Offset = 1 } }, 90);
        // efekt profilu: raz, ~4 s po otwarciu karty
        if (fx && !string.IsNullOrEmpty(u.ProfileFx))
        {
            var played = false;
            grid.SizeChanged += (_, e) => { if (played || e.NewSize.Height < 50) return; played = true; ProfileFx.Play(layer, u.ProfileFx, e.NewSize.Width, e.NewSize.Height); };
        }
        return root;
    }

    /// <summary>6.4: kafelek wizytówki: gra (z godzinami), klip (kliknięcie — wiadomość z filmem), Spotify (teraz słucha), napis.</summary>
    static FrameworkElement ShowcaseTileView(Shell sh, GibCord.Core.User who, ShowcaseTile t, Brush fg, Brush mu, Action close, bool preview)
    {
        FrameworkElement Tile(string icon, Brush iconBg, string title, string? sub) =>
            new Grid { ColumnSpacing = 8 }.Cols("auto", "*").Add(
                U.Box(U.T(icon, 15).With(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.VerticalAlignment = VerticalAlignment.Center; }), iconBg, 8, U.Th(0)).With(b => { b.Width = b.Height = 32; b.VerticalAlignment = VerticalAlignment.Center; }).At(0, 0),
                U.V(0, U.T(title, 12.5, U.Bold, fg).With(x => x.TextTrimming = TextTrimming.CharacterEllipsis), sub is null ? null : U.T(sub, 11, null, mu)).With(p => p.VerticalAlignment = VerticalAlignment.Center).At(0, 1));
        switch (t.K)
        {
            case "game":
                return Tile("🎮", U.Alpha("#6fe3a5", .25), t.Name ?? "Gra", t.Hours is > 0 ? $"{t.Hours} h w grze" : "ulubiona gra");
            case "spotify":
            {
                var a = who.Activity is { Type: "spotify" } act ? act : null;
                return Tile("🎵", U.Alpha("#1db954", .3), a?.Title ?? "Spotify", a is null ? "teraz nic nie gra" : a.ArtistText);
            }
            case "text":
                return U.Box(U.T("„" + (t.T ?? "") + "”", 13, U.Semi, fg, wrap: true), Theme.Transparent, 8, U.Th(4, 2));
            case "clip":
            {
                var w = 288.0; var h = t.Width is > 0 && t.Height is > 0 ? Math.Clamp(w * t.Height.Value / t.Width.Value, 90, 162) : 140;
                var bg = new Border { Height = h, CornerRadius = new CornerRadius(10), Background = U.B("#1a1426") };
                if (Images.Blur(t.Preview, w / h) is { } blur) bg.Background = new ImageBrush { ImageSource = blur, Stretch = Stretch.UniformToFill };
                var play = U.Box(U.I("\uE768", 18, U.B("#ffffff")), U.Alpha("#000000", .5), 22, U.Th(12)).With(b => { b.HorizontalAlignment = HorizontalAlignment.Center; b.VerticalAlignment = VerticalAlignment.Center; });
                var label = U.Box(U.T("🎬 " + (t.Name ?? "Klip"), 11.5, U.Semi, U.B("#ffffff")).With(x => x.TextTrimming = TextTrimming.CharacterEllipsis), U.Alpha("#000000", .45), 6, U.Th(6, 2))
                    .With(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.VerticalAlignment = VerticalAlignment.Bottom; b.Margin = U.Th(6); });
                var g = new Grid().Add(bg, play, label);
                if (!preview && t.ChannelId is long cid && t.Mid is long mid)
                {
                    g.Tip("Otwórz wiadomość z tym klipem");
                    g.Tapped += (_, _) => { close(); sh.JumpToMessage(cid, mid); };
                }
                return g;
            }
        }
        return new Border();
    }
}
