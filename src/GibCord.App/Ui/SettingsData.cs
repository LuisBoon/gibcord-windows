using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GibCord.App.Ui;

/// <summary>
/// 6.7: Ustawienia → „Prywatność i dane” (wariant 3A, jak na stronie): paczka danych (ZIP, raz na dobę, 7 dni),
/// usunięcie konta (14 dni na zmianę zdania — zalogowanie anuluje), stopka z regulaminem.
/// </summary>
public sealed partial class SettingsPage
{
    Microsoft.UI.Dispatching.DispatcherQueueTimer? _exportPoll;
    static readonly System.Globalization.CultureInfo Pl = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
    static string PlDay(long? ms) => ms is long v ? DateTimeOffset.FromUnixTimeMilliseconds(v).ToLocalTime().ToString("d MMMM yyyy", Pl) : "";
    static string PlTime(long? ms) => ms is long v ? DateTimeOffset.FromUnixTimeMilliseconds(v).ToLocalTime().ToString("d MMMM yyyy, HH:mm", Pl) : "";

    void DataSection()
    {
        Title("Prywatność i dane", "Twoje dane należą do Ciebie: możesz je pobrać albo usunąć konto w każdej chwili.");
        var host = new StackPanel { Spacing = 14 };
        host.Add(U.T("Wczytuję…", 13, null, Theme.Mu));
        _body.Add(host);
        Unloaded += (_, _) => _exportPoll?.Stop();
        _ = FillData(host);
    }

    static Border DataCard(string glyph, Brush color, string title, string text, params UIElement?[] extra)
    {
        var icon = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(13), Background = U.W(.06), VerticalAlignment = VerticalAlignment.Top, Child = U.I(glyph, 20, color) };
        var items = new List<UIElement?> { U.T(title, 16, U.Bold), U.T(text, 13, null, Theme.Mu, wrap: true) };
        items.AddRange(extra);
        var body = U.V(8, items.ToArray());
        return new Border
        {
            Background = U.W(.045), CornerRadius = new CornerRadius(14), Padding = U.Th(18, 16), BorderThickness = U.Th(1),
            BorderBrush = ReferenceEquals(color, Theme.Red) ? U.Alpha("#ff6b81", .4) : U.W(.07),
            Child = new Grid { ColumnSpacing = 16 }.Cols("auto", "*").Add(icon.At(0, 0), body.At(0, 1)),
        };
    }

    static TextBlock DataHint(string t) => U.T(t, 12.5, null, Theme.Mu2, wrap: true).With(x => { x.VerticalAlignment = VerticalAlignment.Center; x.MaxWidth = 360; });

    static HyperlinkButton DataLink(string text, string url) => new() { Content = U.T(text, 12.5, U.Semi, Theme.Accent), NavigateUri = new Uri(url), Padding = U.Th(0) };

    async Task FillData(StackPanel host)
    {
        PrivacyInfo p;
        if (Options.Demo)
        {
            var now = Format.NowMs();
            p = new PrivacyInfo { Terms = 1, TermsCurrent = 1, TermsAt = now - 86_400_000, Email = "j***@example.com", EmailVerified = true,
                Export = new ExportInfo { Status = "ready", ReadyAt = now - 600_000, ExpiresAt = now + 7 * 86_400_000L, Size = 2_621_440 } };
        }
        else try { p = await Api.GetPrivacy(); }
        catch (Exception ex) { host.Children.Clear(); host.Add(U.T(GibCordClient.Friendly(ex), 13, null, Theme.Red, wrap: true)); return; }
        if (_section != "data") return;
        host.Children.Clear();
        var ex2 = p.Export;
        var st = ex2?.Status;
        var action = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        if (st == "working")
            action.Add(U.Ghost("Przygotowuję…", () => { }, 36).With(b => b.IsEnabled = false),
                DataHint("Zwykle trwa to od kilku sekund do kilku minut." + (p.Email is not null && p.EmailVerified ? $" Dostaniesz też maila na {p.Email}." : "")));
        else if (st == "ready")
            action.Add(U.Primary($"Pobierz paczkę ({PrivacyText.Size(ex2!.Size ?? 0)})", () => _ = SaveExport(), 36).With(b => b.HorizontalAlignment = HorizontalAlignment.Left),
                DataHint($"Gotowa {PlTime(ex2.ReadyAt)}, do pobrania do {PlDay(ex2.ExpiresAt)}."));
        else
        {
            Button? start = null;
            start = U.Primary("Przygotuj paczkę danych", async () =>
            {
                start!.IsEnabled = false;
                try { await Api.StartExport(); _ = FillData(host); }
                catch (Exception e) { Err(e); start.IsEnabled = true; }
            }, 36).With(b => b.HorizontalAlignment = HorizontalAlignment.Left);
            action.Add(start, DataHint(st == "expired" ? "Poprzednia paczka wygasła." : st == "error" ? $"Poprzednia próba się nie udała ({ex2!.Error ?? "błąd"}) — spróbuj jeszcze raz." : "Ostatnia paczka: nigdy."));
        }
        host.Add(DataCard("", Theme.Green, "Pobierz swoje dane",
            "Paczka ZIP z Twoim profilem, wiadomościami, plikami, które wysłałeś(-aś), listą znajomych i serwerów. Możesz ją przygotować raz na dobę; przez 7 dni będzie do pobrania tutaj.", action));

        string? block = p.OwnedServers.Count > 0 ? $"Najpierw przekaż albo usuń swoje serwery: {string.Join(", ", p.OwnedServers.Select(x => x.Name))} (ustawienia serwera → Przekaż własność)."
            : p.OwnedBots > 0 ? "Najpierw usuń swoje boty (Ustawienia → Moje boty)." : null;
        var del = U.Ghost("Usuń konto…", () => _ = DeleteAccount(), 36).With(b =>
        {
            if (b.Content is TextBlock t) t.Foreground = Theme.Red;
            b.Background = U.Alpha("#ff6b81", .12);
            b.IsEnabled = block is null;
        });
        host.Add(DataCard("", Theme.Red, "Usuń konto",
            "Konto zniknie po 14 dniach. Do tego czasu wystarczy się zalogować, żeby je przywrócić. Potem usuniemy profil, pliki i prywatne rozmowy; Twoje wiadomości na serwerach zostaną podpisane „Usunięty użytkownik”.",
            block is null ? null : U.Box(U.T(block, 12.5, U.Semi, Theme.Fg, wrap: true), U.Alpha("#ff6b81", .14), 10, U.Th(12, 8)),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 }.Add(del, DataHint("Zapytamy o hasło i nazwę konta."))));

        var foot = new WrapPanel { Spacing = 16 };
        foot.Add(U.T(p.TermsCurrent > 0 && p.Terms >= p.TermsCurrent ? $"Zaakceptowano regulamin {PlDay(p.TermsAt)} (wersja {p.Terms})" : "Regulamin czeka na Twoją akceptację", 12.5, null, Theme.Mu2),
            DataLink("Regulamin", "https://gibcord.pl/regulamin"), DataLink("Polityka prywatności", "https://gibcord.pl/prywatnosc"), DataLink("kontakt@gibcord.pl", "mailto:kontakt@gibcord.pl"));
        host.Add(foot.With(f => f.Margin = U.Th(4, 2, 0, 0)));

        // paczka w przygotowaniu — sprawdzaj co 2,5 s, aż będzie gotowa
        _exportPoll?.Stop();
        if (st == "working")
        {
            _exportPoll = DispatcherQueue.CreateTimer();
            _exportPoll.Interval = TimeSpan.FromSeconds(2.5);
            _exportPoll.IsRepeating = false;
            _exportPoll.Tick += (_, _) => { if (_section == "data" && host.XamlRoot is not null) _ = FillData(host); };
            _exportPoll.Start();
        }
    }

    async Task SaveExport()
    {
        try
        {
            var (data, name) = await Api.DownloadExport();
            name ??= $"gibcord-dane-{S.Me.Username}.zip";
            var f = await FileBrowser.SaveFile(XamlRoot, Path.GetFileNameWithoutExtension(name) + ".zip", ".zip");
            if (f is null) return;
            await File.WriteAllBytesAsync(f, data);
            Ok("Zapisano: " + Path.GetFileName(f));
        }
        catch (Exception ex) { _sh.Info("Nie udało się pobrać paczki: " + GibCordClient.Friendly(ex), true); }
    }

    async Task DeleteAccount()
    {
        var name = S.Me.Username;
        var when = PlDay(DateTimeOffset.UtcNow.AddDays(14).ToUnixTimeMilliseconds());
        var pass = new PasswordBox { PlaceholderText = "Hasło", Height = 40, FontSize = 14, CornerRadius = new CornerRadius(10), Padding = U.Th(12, 9) };
        var confirm = new TextBox { PlaceholderText = name, Height = 40, FontSize = 14, CornerRadius = new CornerRadius(10), Padding = U.Th(12, 9), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var err = U.T("", 13, null, Theme.Red, wrap: true);
        var body = U.V(10,
            U.T($"Konto zostanie usunięte {when}. Do tego czasu wystarczy się zalogować, żeby je przywrócić — teraz wylogujemy Cię ze wszystkich urządzeń.", 13.5, null, Theme.Fg, wrap: true),
            U.T("•  usuniemy profil, pliki i prywatne rozmowy,\n•  wiadomości na serwerach zostaną podpisane „Usunięty użytkownik”,\n•  przed usunięciem możesz pobrać paczkę swoich danych.", 13, null, Theme.Mu, wrap: true),
            U.T("HASŁO", 11, U.Bold, Theme.Mu2), pass,
            U.T($"WPISZ NAZWĘ KONTA: {name}", 11, U.Bold, Theme.Mu2), confirm, err);
        body.Width = 440;
        var d = new AppDialog
        {
            Title = "Usunąć konto?", Content = body, PrimaryButtonText = "Usuń konto za 14 dni", CloseButtonText = "Anuluj",
            DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot, RequestedTheme = ElementTheme.Dark,
        };
        long deleteAt = 0;
        d.PrimaryButtonClick += async (_, e) =>
        {
            err.Text = "";
            if (pass.Password.Length == 0) { err.Text = "Wpisz hasło."; e.Cancel = true; return; }
            if (!string.Equals(confirm.Text.Trim().TrimStart('@'), name, StringComparison.OrdinalIgnoreCase)) { err.Text = $"Wpisz dokładnie: {name}"; e.Cancel = true; return; }
            var def = e.GetDeferral();
            d.IsPrimaryButtonEnabled = false;
            try { deleteAt = await Api.DeleteAccount(pass.Password, confirm.Text.Trim()); }
            catch (Exception ex) { err.Text = GibCordClient.Friendly(ex); e.Cancel = true; d.IsPrimaryButtonEnabled = true; }
            finally { def.Complete(); }
        };
        await M.WaitNoDialog(XamlRoot);
        if (await d.ShowAsync() != ContentDialogResult.Primary || deleteAt == 0) return;
        App.Log("Prywatność: konto zaplanowane do usunięcia");
        var sh = _sh;
        sh.CloseSettings();
        var w = sh.W;
        await w.LogoutActive();
        w.ShowLogin($"Konto zostanie usunięte {PlDay(deleteAt)}. Zaloguj się do tego czasu, jeśli zmienisz zdanie.");
    }
}
