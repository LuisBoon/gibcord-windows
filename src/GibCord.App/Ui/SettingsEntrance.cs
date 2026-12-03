using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GibCord.App.Ui;

/// <summary>
/// 6.9.1 (3B): ustawienia → Głos i wideo → „Dźwięk wejścia”: domyślny i osobne na wybranych serwerach oraz w rozmowach prywatnych.
/// Kiedy i co zagra, decyduje serwer (S.Entrance.cs); tutaj wybór, odsłuch i wyciszenie cudzych.
/// </summary>
public sealed partial class SettingsPage
{
    Border EntranceCard()
    {
        var list = new StackPanel { Spacing = 2 };
        var c = _sh.C;
        void Draw()
        {
            list.Children.Clear();
            if (c.Entrance is not { } e) { list.Add(U.T("Wczytywanie…", 12.5, null, Theme.Mu2)); return; }
            FrameworkElement Line(string scope, FrameworkElement icon, string name)
            {
                var (text, dim) = e.Label(scope, c.SoundOf);
                var url = e.UrlFor(scope);
                var pick = new Button
                {
                    Height = 34, Padding = U.Th(12, 0), CornerRadius = new CornerRadius(10), Background = U.W(.08), BorderThickness = U.Th(0), MaxWidth = 240,
                    Content = U.H(8, U.T(text, 13, U.Semi, dim ? Theme.Mu : Theme.Fg).With(t => t.MaxWidth = 180), U.I("", 10, Theme.Mu)),
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pick, $"{name}: {text}. Zmień dźwięk");
                pick.Click += (_, _) => PickEntrance(scope, name);
                var play = U.IconButton("", "Posłuchaj", () => EntranceSound.Listen(_sh, url), 13, 32);
                play.IsEnabled = url is not null;
                return new Grid { ColumnSpacing = 10, Padding = U.Th(8, 5) }.Cols("auto", "*", "auto", "auto").Add(icon.At(0, 0), U.T(name, 13.5, U.Semi).At(0, 1), pick.At(0, 2), play.At(0, 3));
            }
            FrameworkElement Glyph(string g) => U.Box(U.I(g, 14, Theme.Mu).With(i => i.HorizontalAlignment = HorizontalAlignment.Center), U.W(.08), 9).With(b => b.Width = b.Height = 28);
            list.Add(Line(EntranceInfo.Default, Glyph(""), "Domyślny"));
            list.Add(Line(EntranceInfo.Dm, Glyph(""), "Rozmowy prywatne"));
            foreach (var s in S.Servers.OrderByDescending(s => e.Of(s.Id.ToString()) is not null))
                list.Add(Line(s.Id.ToString(), new Avatar(28).SetRaw(s.Name, "#7cc7ff", Api.Abs(s.Icon), null), s.Name + (s.EntranceSounds ? "" : " (wyłączone przez serwer)")));
        }
        async void Load()
        {
            if (c.Offline) { Draw(); return; }
            try { c.SetEntrance(await Api.GetEntrance()); }
            catch (Exception ex) { if (c.Entrance is null) { list.Children.Clear(); list.Add(U.T(GibCordClient.Friendly(ex), 12.5, null, Theme.Red, wrap: true)); } }
        }
        var hear = Toggle("Słyszę dźwięki wejścia innych", !c.EntranceMuted, async v =>
        {
            try { await c.PatchSettings(new() { ["entranceMute"] = !v }); } catch (Exception ex) { Err(ex); }
        });
        var card = Card(Label("Dźwięk wejścia"),
            U.T("Krótki dźwięk (do 3 s), który inni słyszą, gdy wchodzisz do rozmowy. Nie gra na scenie ani przy szybkim powrocie po zerwaniu.", 12.5, null, Theme.Mu, wrap: true),
            list, hear, U.T("Wyłącz, żeby wyciszyć je tylko u siebie. Głośność jest taka jak soundboardu.", 11.5, null, Theme.Mu2, wrap: true));
        void OnEnt() => DispatcherQueue.TryEnqueue(Draw);
        card.Loaded += (_, _) => { c.EntranceChanged -= OnEnt; c.EntranceChanged += OnEnt; };
        card.Unloaded += (_, _) => { c.EntranceChanged -= OnEnt; EntranceSound.StopListening(); };
        Draw();
        Load();
        return card;
    }

    public void DemoPickEntrance(string scope) => PickEntrance(scope, long.TryParse(scope, out var id) ? S.ServerById(id)?.Name ?? "" : "Rozmowy prywatne");

    async void PickEntrance(string scope, string name)
    {
        var c = _sh.C;
        if (c.Entrance is not { } e) return;
        var cur = e.Of(scope);
        AppDialog? d = null;
        async void Do(Func<Task<EntranceInfo>> act)
        {
            try { var r = c.Offline ? e : await act(); c.SetEntrance(r); d?.Hide(); }
            catch (Exception ex) { Err(ex); }
        }
        FrameworkElement Opt(string emoji, string text, string? url, bool on, Action pick)
        {
            var g = new Grid { ColumnSpacing = 10 }.Cols("26", "*", "auto", "auto").Add(
                U.T(emoji, 16).With(t => t.HorizontalAlignment = HorizontalAlignment.Center).At(0, 0), U.T(text, 13.5, on ? U.Bold : U.Semi).At(0, 1),
                on ? U.I("", 13, Theme.Green).At(0, 2) : null,
                url is null ? null : U.IconButton("", "Posłuchaj: " + text, () => EntranceSound.Listen(_sh, url), 12, 28).At(0, 3));
            var row = U.Row(g, pick, on, 10, U.Th(8, 5), U.Th(0, 1));
            row.IsTabStop = true;
            row.KeyDown += (_, k) => { if (k.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space) { k.Handled = true; pick(); } };
            return row;
        }
        static TextBlock Head(string t) => U.T(t.ToUpperInvariant(), 10.5, U.Bold, Theme.Mu2).With(x => x.Margin = U.Th(4, 10, 0, 2));
        var list = new StackPanel { Width = 400 };
        if (scope == EntranceInfo.Default) list.Add(Opt("🚫", "Brak dźwięku", null, cur is null, () => Do(() => Api.DeleteEntrance(scope))));
        else
        {
            list.Add(Opt("↩️", "Jak domyślny", null, cur is null, () => Do(() => Api.DeleteEntrance(scope))));
            list.Add(Opt("🤫", "Cisza", null, cur?.Kind == "off", () => Do(() => Api.SetEntrance(scope, null, null))));
        }
        if (cur?.Kind == "upload") list.Add(Opt("🎵", cur.Name ?? "Własny dźwięk", cur.Url, true, () => d?.Hide()));
        list.Add(U.Ghost("Własny plik (do 3 s i 1 MB)", async () =>
        {
            var f = await FileBrowser.PickFile(_sh.XamlRoot, [".mp3", ".wav", ".ogg", ".webm"], FileBrowser.Place.Music);
            if (f is null) return;
            try
            {
                using var st = await f.OpenStreamForReadAsync();
                if (st.Length > 50_000_000) { _sh.Info("Ten plik jest za duży", true); return; }
                var ms = new MemoryStream();
                await st.CopyToAsync(ms);
                var secs = await EntranceSound.Seconds(ms.ToArray(), f.Name);
                if (EntranceRules.CheckFile(f.Name, ms.Length, secs, e.Max) is { } bad) { _sh.Info(bad, true); return; }
                ms.Position = 0;
                c.SetEntrance(await Api.UploadEntrance(scope, ms, EntranceRules.MimeOf(f.Name)!, EntranceRules.NameOf(f.Name), Math.Min(secs, e.Max.Seconds)));
                d?.Hide();
                Ok("Dźwięk wejścia ustawiony");
            }
            catch (Exception ex) { Err(ex); }
        }, 34).With(b => { b.HorizontalAlignment = HorizontalAlignment.Stretch; b.Margin = U.Th(0, 8, 0, 0); }));
        list.Add(Head("Wbudowane"));
        foreach (var (key, b) in GibCordClient.BuiltinSounds)
            list.Add(Opt(b.Emoji, b.Name, $"/sounds/{key}.mp3", cur is { Kind: "builtin" } && cur.Builtin == key, () => Do(() => Api.SetEntrance(scope, key, null))));
        foreach (var srv in S.Servers.Where(x => x.Sounds.Count > 0))
        {
            list.Add(Head(srv.Name));
            foreach (var snd in srv.Sounds)
            {
                var id = snd.Id;
                list.Add(Opt(snd.Emoji is { Length: > 0 } em ? em : "🔊", snd.Name, snd.Url, cur is { Kind: "sound" } && cur.SoundId == id, () => Do(() => Api.SetEntrance(scope, null, id))));
            }
        }
        list.Add(U.T("Dłuższe dźwięki z serwerów utniemy po 3 sekundach.", 11.5, null, Theme.Mu2, wrap: true).With(t => t.Margin = U.Th(4, 8, 0, 0)));
        d = new AppDialog { Title = scope == EntranceInfo.Default ? "Domyślny dźwięk wejścia" : name, Content = new ScrollViewer { Content = list, MaxHeight = 520 }, CloseButtonText = "Zamknij", XamlRoot = XamlRoot, RequestedTheme = Theme.El };
        await d.ShowAsync();
        EntranceSound.StopListening();
    }
}

/// <summary>6.9.1: odtwarzanie dźwięków wejścia (odsłuch w ustawieniach) i mierzenie własnego pliku.</summary>
static class EntranceSound
{
    static CancellationTokenSource? _listen;
    public static void StopListening() { _listen?.Cancel(); _listen = null; }

    /// <summary>Posłuchaj: najwyżej 3 s, jak u innych. Kolejne kliknięcie zastępuje poprzednie.</summary>
    public static void Listen(Shell sh, string? url)
    {
        StopListening();
        if (url is null) return;
        _listen = new();
        var o = sh.C.Voice.Options;
        Sfx.Play(sh.C.Api.Abs(url), Math.Max(.2, Math.Min(1, o.OutputVolume)), o.OutputDevice, EntranceRules.MaxMs, _listen.Token);
    }

    /// <summary>
    /// Długość pliku w sekundach (0 = nie da się odczytać). MP3, WAV i WebM czyta Windows; OGG tylko, gdy ma do tego składnik — wtedy
    /// długość bierzemy z ostatniej strony OGG (położenie w próbkach).
    /// </summary>
    public static Task<double> Seconds(byte[] data, string name) => Task.Run(() =>
    {
        try
        {
            using var ms = new MemoryStream(data);
            using var r = new NAudio.Wave.StreamMediaFoundationReader(ms);
            if (r.TotalTime.TotalSeconds > 0) return r.TotalTime.TotalSeconds;
        }
        catch (Exception ex) { App.Log("Dźwięk wejścia: Windows nie odczytał pliku — " + ex.Message); }
        return OggInfo.Seconds(data);
    });
}
