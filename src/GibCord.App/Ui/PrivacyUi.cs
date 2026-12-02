using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GibCord.App.Ui;

/// <summary>
/// 6.7: po starcie aplikacji — powitanie, gdy logowanie zatrzymało usuwanie konta, i jednorazowe okno „Regulamin GibCorda”
/// dla kont sprzed 6.7 (me.terms &lt; me.termsCurrent). „Później” = zapytamy przy następnym uruchomieniu.
/// </summary>
static class PrivacyUi
{
    /// <summary>Ustawiane przez ekran logowania, gdy serwer odpowiedział deletionCancelled: true.</summary>
    public static bool PendingUndelete;
    static long _askedFor;

    public static void OnState(Shell? sh)
    {
        if (sh is null || sh.S.Me.Id == 0) return;
        if (PendingUndelete) { PendingUndelete = false; sh.Info("Usuwanie konta zatrzymane — witaj z powrotem!"); }
        var me = sh.S.Me;
        if (me.TermsCurrent <= me.Terms || _askedFor == me.Id || Options.Demo) return;
        _askedFor = me.Id;
        _ = AskTerms(sh);
    }

    /// <summary>Zrzut w CI: okno regulaminu od razu.</summary>
    public static void DemoTerms(Shell sh) { sh.S.Me.TermsCurrent = 1; sh.S.Me.Terms = 0; _ = AskTerms(sh, 0); }

    static TextBlock Bullet(string t) => U.T("•  " + t, 13.5, null, Theme.Mu, wrap: true);

    static HyperlinkButton Link(string text, string url) => new() { Content = U.T(text, 13, U.Semi, Theme.Accent), NavigateUri = new Uri(url), Padding = U.Th(0) };

    static async Task AskTerms(Shell sh, int delayMs = 2500)
    {
        await Task.Delay(delayMs);
        if (sh.S.Me.TermsCurrent <= sh.S.Me.Terms) return;
        await M.WaitNoDialog(sh.XamlRoot);
        FrameworkElement Linki() => U.H(16, Link("Przeczytaj cały regulamin", "https://gibcord.pl/regulamin"), Link("Polityka prywatności", "https://gibcord.pl/prywatnosc")).With(h => h.Margin = U.Th(0, 6, 0, 0));
        // 6.8.1: kto zaakceptował wcześniejszą wersję, dostaje krótki opis zmian (jak na stronie), a nie powitanie regulaminu
        var zmiana = sh.S.Me.Terms >= 1;
        var body = zmiana
            ? U.V(6,
                U.T($"Zmieniliśmy regulamin (wersja {sh.S.Me.TermsCurrent}). Co nowego:", 13.5, null, Theme.Fg, wrap: true),
                Bullet("podaliśmy, kto prowadzi GibCorda, i adres do korespondencji,"),
                Bullet("GibCord jest dla osób, które ukończyły 13 lat; od 13 do 15 lat — za zgodą rodzica lub opiekuna,"),
                Bullet("przy zakładaniu konta adres e-mail jest wymagany (link potwierdzający, odzyskiwanie hasła),"),
                Bullet("polityka prywatności dokładniej opisuje usługi innych firm i przekazywanie danych poza EOG."),
                Linki())
            : U.V(6,
                U.T("GibCord ma teraz regulamin. W skrócie:", 13.5, null, Theme.Fg, wrap: true),
                Bullet("bez treści niezgodnych z prawem, nękania, spamu i oszustw,"),
                Bullet("za to, co piszesz, odpowiadasz Ty; właściciele serwerów moderują swoje serwery,"),
                Bullet("dane możesz w każdej chwili pobrać, a konto usunąć (Ustawienia → Prywatność i dane),"),
                Bullet("nie sprzedajemy danych i nie pokazujemy reklam."),
                Linki());
        body.MaxWidth = 460;
        var d = new AppDialog
        {
            Title = zmiana ? "Nowa wersja regulaminu" : "Regulamin GibCorda", Content = body, PrimaryButtonText = "Akceptuję", CloseButtonText = "Później",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = sh.XamlRoot, RequestedTheme = ElementTheme.Dark, Danger = false, Glyph = "",
        };
        d.PrimaryButtonClick += async (_, e) =>
        {
            var def = e.GetDeferral();
            try { await sh.C.Api.AcceptTerms(); sh.S.Me.Terms = sh.S.Me.TermsCurrent; sh.Info("Dzięki!"); }
            catch (Exception ex) { sh.Info(GibCordClient.Friendly(ex), true); e.Cancel = true; }
            finally { def.Complete(); }
        };
        await d.ShowAsync();
    }
}
