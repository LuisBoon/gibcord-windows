using GibCord.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace GibCord.App.Ui;

/// <summary>
/// 6.7: Pomoc (wariant 8A, jak na stronie) — panel z prawej: wyszukiwanie (bez polskich znaków też), częste pytania,
/// plakietka stanu (status.gibcord.pl), „Zgłoś problem” z dziennikiem aplikacji (bez treści wiadomości; tokeny, hasła i e-maile
/// wycinane tu i jeszcze raz na serwerze) i „Moje zgłoszenia” z odpowiedziami. Odpowiedź przychodzi też jako prywatna wiadomość od „Serwer”.
/// </summary>
public sealed class HelpPanel : Grid, IDisposable
{
    readonly Shell _sh;
    readonly TextBox _q;
    readonly StackPanel _faq = new() { Spacing = 6 };
    readonly StackPanel _mine = new() { Spacing = 8 };
    readonly TextBox _text;
    readonly CheckField _withLog = new() { Content = "Dołącz dziennik aplikacji (bez treści wiadomości)", IsChecked = true };
    readonly TextBlock _preview = new() { FontFamily = new FontFamily("Consolas"), FontSize = 11, Foreground = Theme.Mu, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed, MaxHeight = 260 };
    readonly TextBlock _err = U.T("", 13, null, Theme.Red, wrap: true).With(t => t.Visibility = Visibility.Collapsed);
    readonly Button _send;
    bool _busy;

    sealed record Faq(string Q, string A, string Tags);

    // częste pytania — te same co na stronie (js/pomoc.js), z nazwami przycisków aplikacji na Windows
    static readonly Faq[] Questions =
    [
        new("Nie słychać mnie w rozmowie", "1. Sprawdź, czy mikrofon nie jest wyciszony — przekreślona ikonka mikrofonu na dole listy kanałów.\n2. Ustawienia → Głos i wideo: wybierz właściwy mikrofon i użyj „Test mikrofonu” — pasek powinien skakać, gdy mówisz.\n3. W trybie „Naciśnij, aby mówić” słychać Cię tylko z wciśniętym klawiszem.\n4. Windows: Ustawienia → Prywatność i zabezpieczenia → Mikrofon — dostęp do mikrofonu musi być włączony dla aplikacji klasycznych.", "mikrofon cisza słychać rozmowa głos test"),
        new("Echo, szumy, klawiatura w tle", "Ustawienia → Głos i wideo → „Tłumienie szumów”: AI wycina wentylator i szum, a bramka głosu wycisza klawiaturę, myszkę i stukanie między słowami; AI Max — na głośne miejsca. W rozmowie przełączysz je szybko przyciskiem z falą obok mikrofonu. Echo to najczęściej głośniki zbierane przez mikrofon: najlepiej pomagają słuchawki.", "echo szum szumy klawiatura wentylator redukcja tłumienie ai fala"),
        new("Transmisja się zacina albo jest rozmyta", "Jakość oglądanej transmisji dopasowuje się sama do wielkości okna — w małym podglądzie jest lżejsza, na pełnym ekranie wraca pełna. Jeśli tnie u wszystkich, najczęściej to łącze osoby, która nadaje: niech przy „Udostępnij ekran” wybierze niższą jakość albo 30 klatek. Gdy tnie tylko u Ciebie, sprawdź swoje łącze (Wi-Fi zamiast kabla?) i zamknij inne pobierania.", "transmisja ekran stream tnie zacina rozmyta jakość lag udostępnij"),
        new("Jak dodać GibCorda do ekranu telefonu", "iPhone: otwórz gibcord.pl w Safari → przycisk Udostępnij → Do ekranu początkowego. Tylko tak działają powiadomienia na iPhonie.\nAndroid: w Chrome menu ⋮ → Zainstaluj aplikację (albo „Dodaj do ekranu głównego”).", "telefon iphone android ekran ikonka zainstaluj"),
        new("Nie pamiętam hasła", "Na ekranie logowania wybierz „Nie pamiętasz hasła?” — wyślemy link do ustawienia nowego hasła. Możesz też zalogować się bez hasła: „Wyślij mi kod na maila” i wpisz 6 cyfr z maila. Oba działają tylko z potwierdzonym adresem e-mail — bez niego poproś właściciela GibCorda o nowe hasło.", "hasło haslo zapomniałem logowanie kod mail reset"),
        new("Logowanie dwuetapowe (2FA)", "Ustawienia → Bezpieczeństwo → Logowanie dwuetapowe. Zeskanuj kod QR aplikacją do kodów (np. Google Authenticator) i zapisz kody zapasowe — przydadzą się, gdy zgubisz telefon. Przy logowaniu po haśle (albo kodzie z maila) poprosimy jeszcze o 6 cyfr z aplikacji.", "2fa dwuetapowe bezpieczeństwo kod aplikacja authenticator"),
        new("Jak zaprosić znajomych na serwer", "Kliknij nazwę serwera u góry listy kanałów → „Zaproś znajomych” i wyślij link. Osobę, która już ma konto, dodasz też do znajomych po jej nazwie z @ w zakładce znajomych.", "zaproś zaproszenie znajomi link serwer"),
        new("Aplikacja na Windows i aktualizacje", "Wersja z gibcord.pl/pobierz aktualizuje się sama (Ustawienia → Aplikacja → Aktualizacje). Wersję ze Sklepu Microsoft aktualizuje Sklep — nowa wersja pojawia się tam z opóźnieniem. Konto jest jedno: to samo w aplikacji, na stronie i w telefonie.", "windows aplikacja pobierz sklep exe instalator aktualizacja beta"),
        new("Powiadomienia", "Ustawienia → Powiadomienia: powiadomienia na pulpicie i dźwięk nowej wiadomości. Jeśli nic nie przychodzi, sprawdź w Windows (Ustawienia → System → Powiadomienia), czy GibCord może je pokazywać, i czy kanał nie jest wyciszony. Na telefonie: GibCord na stronie → Ustawienia → Aplikacja → Powiadomienia push.", "powiadomienia push telefon dzwonek pulpit"),
        new("Jak zgłosić złą wiadomość albo osobę", "Prawy przycisk na wiadomości → „Zgłoś wiadomość”. Zgłoszenie trafia do moderatorów serwera i właścicieli GibCorda. Żeby nie widzieć czyichś wiadomości, możesz tę osobę zablokować (prawy przycisk na osobie → Zablokuj).", "zgłoś zgłoszenie spam obraża blokuj moderacja"),
    ];

    static readonly Dictionary<string, (string Label, Brush Color)> StatusLabels = new()
    {
        ["nowe"] = ("czeka na odpowiedź", Theme.Mu), ["odpowiedziane"] = ("odpowiedziane", Theme.Green), ["zamkniete"] = ("zamknięte", Theme.Mu2),
    };

    public HelpPanel(Shell sh)
    {
        _sh = sh;
        this.Rows("auto", "*");
        var ok = Options.Demo || sh.C.Status == GatewayStatus.Connected;
        var pill = new HyperlinkButton
        {
            NavigateUri = new Uri("https://status.gibcord.pl"), Padding = U.Th(10, 4), CornerRadius = new CornerRadius(12), Background = U.W(.07),
            Content = U.H(6, new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = ok ? Theme.Green : Theme.Yellow, VerticalAlignment = VerticalAlignment.Center },
                U.T(ok ? "Wszystko działa" : "Brak połączenia", 12, U.Semi, ok ? Theme.Green : Theme.Yellow)),
        };
        ToolTipService.SetToolTip(pill, "Stan usług GibCorda — status.gibcord.pl");
        var head = new Grid { Padding = U.Th(14, 10, 8, 6), ColumnSpacing = 8 }.Cols("auto", "*", "auto", "auto").Add(
            U.I("", 16, Theme.Accent).At(0, 0), U.T("Pomoc", 16, U.Bold).At(0, 1), pill.At(0, 2),
            U.IconButton(G.Close, "Zamknij (Esc)", sh.CloseSidePanel, 14, 32).At(0, 3));

        _q = new TextBox { PlaceholderText = "np. nie słychać mnie", Header = U.T("Szukaj w pomocy", 12, U.Semi, Theme.Mu), FontSize = 14, CornerRadius = new CornerRadius(10), IsSpellCheckEnabled = false };
        _q.TextChanged += (_, _) => DrawFaq();

        _text = new TextBox
        {
            Header = U.T("Co się stało?", 12, U.Semi, Theme.Mu), PlaceholderText = "np. Transmisja Jana zacina się co kilka sekund", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MaxLength = 2000, MinHeight = 110, FontSize = 13.5, CornerRadius = new CornerRadius(10),
        };
        var showLog = new HyperlinkButton { Content = U.T("Pokaż, co zostanie wysłane", 12.5, U.Semi, Theme.Accent), Padding = U.Th(0) };
        showLog.Click += (_, _) =>
        {
            var on = _preview.Visibility != Visibility.Visible;
            _preview.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            showLog.Content = U.T(on ? "Ukryj podgląd" : "Pokaż, co zostanie wysłane", 12.5, U.Semi, Theme.Accent);
            if (on) _preview.Text = Preview();
        };
        _withLog.Click += (_, _) => { if (_preview.Visibility == Visibility.Visible) _preview.Text = Preview(); };
        _send = U.Primary("Wyślij zgłoszenie", () => _ = Send(), 40);

        var body = U.V(12,
            _q, _faq,
            U.HLine(.1).With(l => l.Margin = U.Th(0, 6)),
            U.T("Zgłoś problem", 15, U.Bold),
            _text, _withLog, showLog,
            new ScrollViewer { Content = _preview, MaxHeight = 260, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            _err, _send,
            U.T("Odpowiedź przyjdzie jako prywatna wiadomość od konta „Serwer”.", 11.5, null, Theme.Mu2, wrap: true),
            _mine);
        body.Padding = U.Th(14, 4, 14, 20);
        this.Add(head.At(0), U.Scroll(body).At(1));
        KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; sh.CloseSidePanel(); } };
        DrawFaq();
        _ = LoadMine();
        Loaded += (_, _) => _q.Focus(FocusState.Programmatic);
    }

    public void Dispose() { }

    public void FocusSearch() => _q.Focus(FocusState.Programmatic);

    void DrawFaq()
    {
        _faq.Children.Clear();
        var q = _q.Text;
        var list = Questions.Where(f => PrivacyText.Matches(q, f.Q, f.A, f.Tags)).ToList();
        if (list.Count == 0) { _faq.Add(U.T("Nic nie znaleziono. Opisz problem niżej — odpiszemy.", 13, null, Theme.Mu, wrap: true)); return; }
        var open = q.Trim().Length > 0 && list.Count <= 2;
        foreach (var f in list) _faq.Add(FaqItem(f, open));
    }

    static Border FaqItem(Faq f, bool open)
    {
        var answer = U.T(f.A, 13, null, Theme.Mu, wrap: true).With(t => { t.Visibility = open ? Visibility.Visible : Visibility.Collapsed; t.Margin = U.Th(0, 6, 0, 2); t.IsTextSelectionEnabled = true; });
        var chev = U.I(open ? "" : "", 11, Theme.Mu2);
        var headRow = new Grid { ColumnSpacing = 8, Background = Theme.Transparent }.Cols("*", "auto").Add(U.T(f.Q, 13.5, U.Semi, Theme.Fg, wrap: true).At(0, 0), chev.At(0, 1));
        var card = new Border { Background = U.W(.05), CornerRadius = new CornerRadius(10), Padding = U.Th(12, 10), Child = U.V(0, headRow, answer) };
        headRow.Tapped += (_, _) =>
        {
            var show = answer.Visibility != Visibility.Visible;
            answer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            chev.Glyph = show ? "" : "";
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, f.Q);
        return card;
    }

    object Info()
    {
        var w = App.Window;
        return new
        {
            system = $"Windows {Environment.OSVersion.Version}",
            aplikacja = $"GibCord {Updater.Version} ({(Platform.IsPackaged ? "ze Sklepu" : "z instalatora")})",
            okno = $"{(int)_sh.ActualWidth}×{(int)_sh.ActualHeight}",
            polaczenie = _sh.C.Status == GatewayStatus.Connected,
            wRozmowie = _sh.C.VoiceChannelId != 0,
            jezyk = System.Globalization.CultureInfo.CurrentUICulture.Name,
            strefa = TimeZoneInfo.Local.Id,
            beta = App.Prefs.BetaUpdates,
        };
    }

    string LogText() => PrivacyText.Scrub(ErrorReport.Scrub(App.LogTail(200)));

    string Preview()
    {
        var info = System.Text.Json.JsonSerializer.Serialize(Info(), new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return info + "\n\n" + (_withLog.IsChecked == true ? (LogText() is { Length: > 0 } l ? l : "(dziennik jest pusty)") : "(bez dziennika)");
    }

    void SetErr(string? m) { _err.Text = m ?? ""; _err.Visibility = string.IsNullOrEmpty(m) ? Visibility.Collapsed : Visibility.Visible; }

    async Task Send()
    {
        if (_busy) return;
        var text = _text.Text.Trim();
        SetErr(null);
        if (text.Length < 5) { SetErr("Opisz problem w kilku słowach."); _text.Focus(FocusState.Programmatic); return; }
        _busy = true; _send.IsEnabled = false;
        try
        {
            await _sh.C.Api.SupportSend(text, _withLog.IsChecked == true ? LogText() : "", Info());
            _text.Text = "";
            _sh.Info("Zgłoszenie wysłane — odpiszemy w prywatnej wiadomości");
            App.Log("Pomoc: zgłoszenie wysłane");
            await LoadMine();
        }
        catch (Exception ex) { SetErr(GibCordClient.Friendly(ex)); }
        finally { _busy = false; _send.IsEnabled = true; }
    }

    async Task LoadMine()
    {
        List<SupportTicket> list;
        if (Options.Demo)
            list = [new SupportTicket { Id = 1, Text = "Transmisja Jana zacina się co kilka sekund, u innych też.", Status = "odpowiedziane", CreatedAt = Format.NowMs() - 3_600_000,
                Replies = [new SupportReply { FromAdmin = true, Text = "Dzięki! U Jana łącze było zajęte pobieraniem — po zamknięciu go transmisja działa płynnie.", At = Format.NowMs() - 1_800_000 }] }];
        else try { list = await _sh.C.Api.SupportMine(); } catch { return; }
        _mine.Children.Clear();
        if (list.Count == 0) return;
        _mine.Add(U.HLine(.1).With(l => l.Margin = U.Th(0, 6)), U.T("Moje zgłoszenia", 15, U.Bold));
        foreach (var t in list.Take(5)) _mine.Add(Ticket(t));
    }

    Border Ticket(SupportTicket t)
    {
        var (label, color) = StatusLabels.TryGetValue(t.Status, out var v) ? v : (t.Status, Theme.Mu);
        var when = Format.Local(t.CreatedAt).ToString("d MMM, HH:mm", System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));
        var box = U.V(6,
            U.H(8, U.Box(U.T(label, 11.5, U.Semi, color), U.W(.07), 8, U.Th(8, 2)), U.T(when, 11.5, null, Theme.Mu2).With(x => x.VerticalAlignment = VerticalAlignment.Center)),
            U.T(t.Text.Length > 160 ? t.Text[..160] + "…" : t.Text, 13, null, Theme.Fg, wrap: true));
        foreach (var r in t.Replies)
            box.Add(U.T((r.FromAdmin ? "GibCord: " : "Ty: ") + r.Text, 12.5, r.FromAdmin ? U.Semi : null, r.FromAdmin ? Theme.Accent : Theme.Mu, wrap: true));
        if (t.Status != "zamkniete")
        {
            var more = new HyperlinkButton { Content = U.T("Dopisz coś", 12.5, U.Semi, Theme.Accent), Padding = U.Th(0) };
            more.Click += (_, _) =>
            {
                var ta = new TextBox { Header = U.T("Dopisek", 12, U.Semi, Theme.Mu), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 2000, MinHeight = 70, FontSize = 13, CornerRadius = new CornerRadius(10) };
                Button? go = null;
                go = U.Primary("Wyślij", async () =>
                {
                    var text = ta.Text.Trim();
                    if (text.Length == 0) return;
                    go!.IsEnabled = false;
                    try { await _sh.C.Api.SupportReply(t.Id, text); _sh.Info("Dopisano"); await LoadMine(); }
                    catch (Exception ex) { _sh.Info(GibCordClient.Friendly(ex), true); go.IsEnabled = true; }
                }, 34);
                var i = box.Children.IndexOf(more);
                box.Children.RemoveAt(i);
                box.Children.Insert(i, U.V(6, ta, go));
                ta.Focus(FocusState.Programmatic);
            };
            box.Add(more);
        }
        return new Border { Background = U.W(.045), CornerRadius = new CornerRadius(10), Padding = U.Th(12, 10), Child = box };
    }
}
