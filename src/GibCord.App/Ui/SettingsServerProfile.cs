using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GibCord.App.Ui;

/// <summary>
/// 6.9.1 (6B): pełny profil na każdym serwerze — „Mój profil” z zakładkami „Ogólny | serwer…”. Na serwerze osobno: nick, awatar, baner (obraz i kolor),
/// zaimki, opis, ramka, efekt, kolory karty i styl nicku. Puste / „Jak w ogólnym” = z profilu ogólnego, „Brak tutaj” przy ramce i efekcie = „none”.
/// </summary>
public sealed partial class SettingsPage
{
    /// <summary>Którą zakładkę otworzyć (menu serwera → „Mój profil na tym serwerze”); 0 = ogólny.</summary>
    public static long WantServerProfile;
    long _profileServer;

    void ProfileSection()
    {
        if (!_sh.C.Feature("serverProfiles") || S.Servers.Count == 0) { Profile(); return; }
        if (WantServerProfile != 0) { _profileServer = WantServerProfile; WantServerProfile = 0; }
        if (_profileServer != 0 && S.MemberOf(S.ServerById(_profileServer), S.Me.Id) is null) _profileServer = 0;
        _body.Add(ProfileTabs());
        if (_profileServer == 0) Profile(); else ServerProfilePane(S.ServerById(_profileServer)!);
    }

    FrameworkElement ProfileTabs()
    {
        var row = U.H(6);
        FrameworkElement? current = null;
        void Tab(long id, FrameworkElement icon, string name, bool own)
        {
            var on = _profileServer == id;
            var dot = own ? new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 7, Height = 7, Fill = Theme.Green, VerticalAlignment = VerticalAlignment.Center } : null;
            dot?.Tip("Masz tu osobny profil");
            var b = new Button
            {
                Content = U.H(7, icon, U.T(name, 13, U.Semi, on ? Theme.Accent : Theme.Mu).With(t => t.MaxWidth = 150), dot), Height = 38, Padding = U.Th(id == 0 ? 14 : 7, 0, 14, 0),
                CornerRadius = new CornerRadius(19), Background = on ? Theme.AccentA(.16) : U.W(.05), BorderBrush = on ? Theme.Accent : U.W(.1), BorderThickness = U.Th(1),
            };
            b.Click += (_, _) => { if (_profileServer == id) return; _profileServer = id; Draw(); _sv.ChangeView(null, 0, null, true); };
            if (on) current = b;
            row.Add(b);
        }
        Tab(0, U.I("", 14, _profileServer == 0 ? Theme.Accent : Theme.Mu), "Ogólny", false);
        foreach (var s in S.Servers) Tab(s.Id, new Avatar(26).SetRaw(s.Name, "#7cc7ff", Api.Abs(s.Icon), null), s.Name, ServerLook.HasOwn(S.MemberOf(s, S.Me.Id)));
        var sc = new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, Padding = U.Th(0, 0, 0, 12) };
        sc.Loaded += (_, _) => current?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        return sc;
    }

    void ServerProfilePane(Server srv)
    {
        var me = S.Me;
        var was = S.MemberOf(srv, me.Id)!.Copy();
        var dr = was.Copy();
        if (!ProfileLook.ValidTheme(dr.ProfileTheme)) dr.ProfileTheme = null;
        _body.MaxWidth = 1100;
        Title("Mój profil na serwerze", $"Tak widzą Cię osoby na {srv.Name}. Czego tu nie zmienisz, zostaje jak w profilu ogólnym.");

        var preview = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Left };
        var nick = new TextBox { Text = dr.Nick ?? "", PlaceholderText = me.Name, MaxLength = 32 };
        var pronouns = new TextBox { Text = dr.Pronouns ?? "", PlaceholderText = string.IsNullOrEmpty(me.Pronouns) ? "jak w ogólnym" : me.Pronouns, MaxLength = 40 };
        var bio = new TextBox { Text = dr.Bio ?? "", PlaceholderText = string.IsNullOrEmpty(me.Bio) ? "jak w ogólnym" : me.Bio, MaxLength = 190, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 90 };
        var bioCount = U.T($"{bio.Text.Length}/190. Puste pole = opis z profilu ogólnego.", 11, null, Theme.Mu2, wrap: true);
        void Preview(bool fx = false)
        {
            dr.Pronouns = pronouns.Text.Trim(); dr.Bio = bio.Text.Trim();
            preview.Content = ProfileCard.Build(_sh, me.Id, () => { }, ServerLook.Merge(me, dr), fx, srv, nick.Text.Trim());
        }

        // ── awatar i baner (obrazki zapisują się od razu) ──
        var avHost = new ContentControl();
        var banHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        async void Picture(string what, bool remove, string ok)
        {
            try
            {
                System.Text.Json.JsonElement r;
                if (remove) r = await Api.DeleteJson($"servers/{srv.Id}/members/@me/{what}");
                else
                {
                    if (await PickImage() is not { } img) return;
                    using var data = img.Data;
                    r = await Api.PostImage($"servers/{srv.Id}/members/@me/{what}", data, img.Mime);
                }
                if (r.To<Member>() is { UserId: > 0 } m) { S.PutMember(srv.Id, m); dr.Avatar = was.Avatar = m.Avatar; dr.Banner = was.Banner = m.Banner; }
                Ok(ok);
                Pictures(); DrawDecor(); Preview();
            }
            catch (Exception ex) { Err(ex); }
        }
        void Pictures()
        {
            avHost.Content = U.H(14, new Avatar(72).Set(S, Api, me.Id, srv), U.V(8, U.Ghost("Inny awatar tutaj", () => Picture("avatar", false, "Awatar na serwerze zmieniony"), 34),
                dr.Avatar is not null ? U.Ghost("Awatar jak w ogólnym", () => Picture("avatar", true, "Wrócił awatar z profilu ogólnego"), 34) : null));
            banHost.Content = U.V(8, new WrapPanel { Spacing = 8 }.Add(U.Ghost("Obraz lub GIF tutaj", () => Picture("banner", false, "Baner na serwerze zmieniony"), 34),
                    dr.Banner is not null ? U.Ghost("Usuń obraz tutaj", () => Picture("banner", true, "Obraz banera na serwerze usunięty"), 34) : null),
                Swatches(dr.BannerColor, c => { dr.BannerColor = c; Pictures(); Preview(); }, true),
                U.T("Pierwsze kółko = jak w ogólnym. Obraz albo kolor ustawiony tutaj zastępuje cały baner z profilu ogólnego; kolor widać, gdy nie ma obrazu.", 11.5, null, Theme.Mu2, wrap: true));
        }

        // ── styl nicku ──
        var nameEd = NameStyleEditor.Build(dr.NameStyle, inherit: true, () => nick.Text.Trim() is { Length: > 0 } n ? n : me.Name, () => S.NameColor(me.Id, srv), v => { dr.NameStyle = v; Preview(); }, out var redrawName);

        // ── ramka i efekt ──
        var decoWrap = new WrapPanel { Spacing = 8 };
        void DrawDecor()
        {
            decoWrap.Children.Clear();
            void Tile(string? id, string name)
            {
                var on = (string.IsNullOrEmpty(dr.Decor) ? null : dr.Decor) == id;
                var av = new Avatar(44).Set(S, Api, me.Id, srv).SetDecor(id switch { null => me.Decor, ServerLook.None => null, _ => id }, Api);
                av.HorizontalAlignment = HorizontalAlignment.Center;
                av.Margin = U.Th(0, 8, 0, 4);
                var t = new Border
                {
                    Width = 92, Height = 92, CornerRadius = new CornerRadius(12), Background = on ? Theme.AccentA(.18) : U.W(.04), BorderBrush = on ? Theme.Accent : U.W(.08), BorderThickness = U.Th(on ? 2 : 1),
                    Child = U.V(2, av, U.T(name, 11, on ? U.Bold : U.Semi, on ? Theme.Fg : Theme.Mu).With(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.MaxWidth = 84; })),
                };
                t.Tip(name);
                t.Tapped += (_, _) => { dr.Decor = id; DrawDecor(); Preview(); };
                Motion.Pressable(t, .95f);
                decoWrap.Children.Add(t);
            }
            Tile(null, "Jak w ogólnym");
            Tile(ServerLook.None, "Brak tutaj");
            foreach (var d in ProfileLook.Catalog.Decor) Tile(d.Id, d.Name);
        }
        var fxWrap = new WrapPanel { Spacing = 6 };
        void DrawFx()
        {
            fxWrap.Children.Clear();
            void Chip(string? id, string name)
            {
                var c = new ChipField { Content = name, IsChecked = (string.IsNullOrEmpty(dr.ProfileFx) ? null : dr.ProfileFx) == id };
                c.Click += (_, _) => { dr.ProfileFx = id; DrawFx(); Preview(true); };
                fxWrap.Children.Add(c);
            }
            Chip(null, "Jak w ogólnym");
            Chip(ServerLook.None, "Brak tutaj");
            foreach (var f in ProfileLook.Catalog.Fx) Chip(f.Id, f.Name);
        }

        // ── kolory karty ──
        var colHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void DrawColors()
        {
            var t = dr.ProfileTheme;
            void Set(List<string>? v) { dr.ProfileTheme = v; DrawColors(); Preview(); }
            ChipField Chip(string name, bool on, Action a) { var c = new ChipField { Content = name, IsChecked = on }; c.Click += (_, _) => a(); return c; }
            var kinds = new WrapPanel { Spacing = 6 }.Add(Chip("Jak w ogólnym", t is null, () => Set(null)),
                Chip("Osobne tutaj", t is not null, () => Set(t ?? (ProfileLook.ValidTheme(me.ProfileTheme) ? [.. me.ProfileTheme!] : ["#4a2f7a", "#aa4d77"]))));
            if (t is null) { colHost.Content = kinds; return; }
            var row = new WrapPanel { Spacing = 8 }.Add(
                ColorButton.Make(t[0], "Kolor u góry karty", h => Set([h, t[1]])), ColorButton.Make(t[1], "Kolor u dołu karty", h => Set([t[0], h])));
            foreach (var (name, c1, c2) in ProfileLook.Presets)
            {
                var p = new Border
                {
                    Width = 32, Height = 32, CornerRadius = new CornerRadius(16), BorderBrush = U.W(.2), BorderThickness = U.Th(1),
                    Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop { Color = U.C(c1), Offset = 0 }, new GradientStop { Color = U.C(c2), Offset = 1 } }, 90),
                };
                p.Tip(name);
                p.Tapped += (_, _) => Set([c1, c2]);
                row.Children.Add(p);
            }
            colHost.Content = U.V(10, kinds, row);
        }

        void All() { Pictures(); DrawDecor(); DrawFx(); DrawColors(); Preview(); }
        All();
        LoadCatalog(() => { DrawDecor(); DrawFx(); });
        nick.TextChanged += (_, _) => { redrawName(); Preview(); };
        pronouns.TextChanged += (_, _) => Preview();
        bio.TextChanged += (_, _) => bioCount.Text = $"{bio.Text.Length}/190. Puste pole = opis z profilu ogólnego.";
        bio.LostFocus += (_, _) => Preview();

        Button? save = null;
        save = U.Primary("Zapisz profil na serwerze", async () =>
        {
            save!.IsEnabled = false;
            try
            {
                dr.Pronouns = pronouns.Text.Trim(); dr.Bio = bio.Text.Trim();
                var newNick = nick.Text.Trim();
                if (newNick != (was.Nick ?? ""))
                {
                    await Api.SetNick(srv.Id, 0, newNick);
                    if (S.MemberOf(srv, me.Id)?.Copy() is { } mm) { mm.Nick = newNick.Length == 0 ? null : newNick; S.PutMember(srv.Id, mm); }
                }
                var diff = ServerLook.Diff(was, dr);
                if (diff.Count > 0) S.PutMember(srv.Id, await Api.PatchServerProfile(srv.Id, diff));
                Ok("Zapisano profil na serwerze");
                if (_section == "profile" && _profileServer == srv.Id) Draw();
            }
            catch (Exception ex) { Err(ex); save.IsEnabled = true; }
        }, 42).With(b => { b.HorizontalAlignment = HorizontalAlignment.Left; b.Width = 260; });
        var reset = U.Ghost("Wszystko jak w ogólnym", () =>
        {
            nick.Text = pronouns.Text = bio.Text = "";
            dr.BannerColor = dr.Decor = dr.ProfileFx = null; dr.ProfileTheme = null; dr.NameStyle = null;
            All();
            Ok("Kliknij „Zapisz”, żeby zatwierdzić. Awatar i obraz banera przywrócisz osobno.");
        }, 42);

        var form = U.V(10,
            Card(Label("Awatar na tym serwerze"), avHost),
            Card(Label("Nick na tym serwerze"), nick, Label("Zaimki"), pronouns, Label("O mnie"), bio, bioCount),
            Card(Label("Baner"), banHost),
            _sh.C.Feature("nameStyles") ? Card(Label("Styl nicku"), srv.NameStyles ? null : U.T("Na tym serwerze style nicków są wyłączone, więc nick wygląda zwyczajnie. Wybór i tak się zapisze.", 12.5, null, Theme.Yellow, wrap: true), nameEd) : null,
            Card(Label("Ramka wokół awatara"), decoWrap),
            Card(Label("Efekt karty profilu"), fxWrap),
            Card(Label("Kolory karty profilu"), colHost),
            new WrapPanel { Spacing = 8 }.Add(save, reset));
        var card = U.V(8, Label("Podgląd"), new Border { Child = preview, Background = Theme.Surface, CornerRadius = new CornerRadius(14), HorizontalAlignment = HorizontalAlignment.Left });
        card.VerticalAlignment = VerticalAlignment.Top;
        // szerokie okno: podgląd obok; wąskie: nad formularzem
        if (_sh.ActualWidth > 1150 || GibCord.App.Options.Demo) _body.Add(new Grid { ColumnSpacing = 24 }.Cols("*", "auto").Add(form.At(0, 0), card.At(0, 1)));
        else _body.Add(card, form);
    }
}
