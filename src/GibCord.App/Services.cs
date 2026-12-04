using System.Windows.Input;
using System.Runtime.InteropServices;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Microsoft.Windows.BadgeNotifications;
using Velopack;
using Velopack.Sources;

namespace GibCord.App;

/// <summary>Powiadomienia Windows (dymki w rogu ekranu i centrum powiadomień).</summary>
public static class Toasts
{
    static bool _ok;

    /// <summary>Odpowiedź wpisana w dymku (klucz rozmowy, tekst) i „Oznacz jako przeczytane” — bez otwierania okna.</summary>
    public static Action<long, string>? Reply;
    public static Action<long>? MarkRead;
    /// <summary>Kliknięcie w powiadomienie z konta w tle: (konto, klucz rozmowy).</summary>
    public static Action<long, long>? OpenAccount;
    /// <summary>6.2: „Przytnij i wyślij” z powiadomienia o zapisanym klipie (ścieżka pliku).</summary>
    public static Action<string>? OpenClip;

    public static void Init(Action<long> open)
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, a) =>
            {
                a.Arguments.TryGetValue("c", out var cs);
                a.Arguments.TryGetValue("a", out var act);
                long.TryParse(cs, out var cid);
                if (a.Arguments.TryGetValue("acc", out var accs) && long.TryParse(accs, out var acc) && acc != 0) { OpenAccount?.Invoke(acc, cid); return; }
                a.Arguments.TryGetValue("p", out var clipPath);
                switch (act)
                {
                    case "clip" when !string.IsNullOrEmpty(clipPath):
                        OpenClip?.Invoke(clipPath);
                        return;
                    case "folder" when !string.IsNullOrEmpty(clipPath):
                        try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + clipPath + "\""); } catch { }
                        return;
                    case "reply" when a.UserInput.TryGetValue("odp", out var text) && !string.IsNullOrWhiteSpace(text):
                        Reply?.Invoke(cid, text);
                        return;
                    case "reply":
                        return;
                    case "read":
                        MarkRead?.Invoke(cid);
                        return;
                }
                open(cid);
            };
            AppNotificationManager.Default.Register();
            _ok = true;
        }
        catch (Exception ex) { App.Log("Powiadomienia niedostępne: " + ex.Message); }
    }

    /// <summary><paramref name="body"/> null = sam tytuł (6.7.1: w trakcie transmisji ekranu bez treści wiadomości).</summary>
    public static void Show(string title, string? body, long channelId, string group, bool canReply = false, long account = 0)
    {
        if (!_ok) return;
        try
        {
            var b = new AppNotificationBuilder()
                .AddArgument("c", channelId.ToString())
                .AddArgument("acc", account.ToString())
                .AddText(title);
            if (body is not null) b.AddText(string.IsNullOrWhiteSpace(body) ? "Nowa wiadomość" : body);
            if (canReply && channelId != 0)
            {
                // odpowiedź prosto z dymka (jak w komunikatorach na telefonie)
                b.AddTextBox("odp", "Napisz odpowiedź…", "")
                 .AddButton(new AppNotificationButton("Wyślij").AddArgument("a", "reply").AddArgument("c", channelId.ToString()).SetInputId("odp"))
                 .AddButton(new AppNotificationButton("Przeczytane").AddArgument("a", "read").AddArgument("c", channelId.ToString()));
            }
            var n = b.BuildNotification();
            n.Group = group;
            AppNotificationManager.Default.Show(n);
        }
        catch (Exception ex) { App.Log("Powiadomienie: " + ex.Message); }
    }

    /// <summary>6.2: klip zapisany (ścieżka) albo błąd zapisu (null).</summary>
    public static void ShowClip(string? path, string text)
    {
        if (!_ok) return;
        try
        {
            var b = new AppNotificationBuilder().AddText(path is null ? "Klip nie zapisany" : "Klip zapisany").AddText(text);
            if (path is not null)
            {
                b.AddArgument("a", "clip").AddArgument("p", path)
                 .AddButton(new AppNotificationButton("Przytnij i wyślij").AddArgument("a", "clip").AddArgument("p", path))
                 .AddButton(new AppNotificationButton("Pokaż w folderze").AddArgument("a", "folder").AddArgument("p", path));
            }
            var n = b.BuildNotification();
            n.Group = "klipy";
            AppNotificationManager.Default.Show(n);
        }
        catch (Exception ex) { App.Log("Powiadomienie (klip): " + ex.Message); }
    }

    public static void ClearFor(long channelId)
    {
        if (!_ok) return;
        try { _ = AppNotificationManager.Default.RemoveByGroupAsync("c" + channelId); } catch { }
    }

    public static void Unregister()
    {
        if (!_ok) return;
        try { AppNotificationManager.Default.Unregister(); } catch { }
    }
}

/// <summary>Licznik na ikonie w pasku zadań.</summary>
public static class Badge
{
    public static void Set(int n)
    {
        try
        {
            if (n > 0) BadgeNotificationManager.Current.SetBadgeAsCount((uint)n);
            else BadgeNotificationManager.Current.ClearBadge();
        }
        catch { /* niedostępne w starszym Windowsie — trudno */ }
    }
}

/// <summary>
/// 6.9.1 (5C): ikona aplikacji — Gibek w sześciu kolorach (settings.appIcon): okno, pasek zadań i zasobnik. Pliki: Assets/Ikony (tools/wyglad/ikony.mjs).
/// Skróty na pulpicie i w menu Start zostają z ikoną domyślną; wersja ze Sklepu może na pasku zadań pokazywać ikonę paczki (tak decyduje Windows).
/// </summary>
public static class AppIcon
{
    public static string Id { get; private set; } = "domyslna";
    static string Asset(params string[] p) => Path.Combine([AppContext.BaseDirectory, "Assets", .. p]);
    static bool Own => Id != "domyslna";
    /// <summary>Ikona okna (też okienka transmisji i aktualizacji).</summary>
    public static string Ico => Own ? Asset("Ikony", Id + ".ico") : Asset("gibcord.ico");
    internal static string TrayFile => Own ? Path.Combine("Ikony", Id + ".ico") : "tray.ico";
    internal static string TrayUnreadFile => Own ? Path.Combine("Ikony", Id + "-nowe.ico") : "tray-unread.ico";
    /// <summary>Obrazek do wyboru w ustawieniach.</summary>
    public static Uri Picture(string id) => new(id == "domyslna" ? Asset("gibcord.png") : Asset("Ikony", id + ".png"));

    /// <summary>Tylko zapamiętuje wybór (nieznany albo bez pliku = domyślna). Zwraca, czy coś się zmieniło.</summary>
    public static bool Use(string? id)
    {
        var want = GibCord.Core.Themes.NormalizeIcon(id);
        if (want != "domyslna" && !File.Exists(Asset("Ikony", want + ".ico"))) want = "domyslna";
        if (want == Id) return false;
        Id = want;
        return true;
    }

    /// <summary>Zmiana w działającej aplikacji: okno główne i zasobnik.</summary>
    public static void Set(MainWindow w, string? id)
    {
        if (!Use(id)) return;
        App.Prefs.AppIcon = Id;
        App.Prefs.Save();
        try { w.AppWindow.SetIcon(Ico); } catch (Exception ex) { App.Log("Ikona okna: " + ex.Message); }
        try { Tray.ReloadIcons(); } catch (Exception ex) { App.Log("Ikona zasobnika: " + ex.Message); }
    }
}

public sealed class RelayCommand(Action run) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}

/// <summary>
/// Ikona w zasobniku (obok zegara): GibCord działa po zamknięciu okna, jak Discord.
/// Czysty Win32 (Shell_NotifyIcon + podklasa okna), bez dodatkowych bibliotek.
/// </summary>
public static partial class Tray
{
    const uint WM_APP_TRAY = 0x8000 + 17, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    static MainWindow? _w;
    static IntPtr _icon, _iconUnread;
    static bool _added, _unread;
    static uint _taskbarCreated;
    static SubclassProc? _proc;
    static string _tip = "GibCord";
    public static bool Available => _added;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public uint cbSize; public IntPtr hWnd; public uint uID; public uint uFlags; public uint uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState; public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATAW data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id);
    [DllImport("comctl32.dll")] static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadImageW(IntPtr hinst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    static IntPtr LoadIco(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", file);
        return LoadImageW(IntPtr.Zero, path, 1 /* IMAGE_ICON */, 16, 16, 0x10 /* LR_LOADFROMFILE */);
    }

    public static void Init(MainWindow w)
    {
        try
        {
            _w = w;
            _icon = LoadIco(AppIcon.TrayFile);
            _iconUnread = LoadIco(AppIcon.TrayUnreadFile);
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            _proc = WndProc;
            SetWindowSubclass(w.Hwnd, _proc, (UIntPtr)17, UIntPtr.Zero);
            Add();
        }
        catch (Exception ex) { App.Log("Zasobnik niedostępny: " + ex.Message); }
    }

    static NOTIFYICONDATAW Data() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(), hWnd = _w!.Hwnd, uID = 1, uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_APP_TRAY, hIcon = _unread ? _iconUnread : _icon, szTip = _tip, szInfo = "", szInfoTitle = "",
    };

    static void Add()
    {
        var d = Data();
        _added = Shell_NotifyIconW(NIM_ADD, ref d);
        if (!_added) App.Log("Zasobnik: Shell_NotifyIcon(NIM_ADD) nie wyszło");
    }

    static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == WM_APP_TRAY)
        {
            // wyjątek w wywołaniu z natywnej pętli zamknąłby program bez śladu w dzienniku
            try
            {
                var ev = (uint)(lParam.ToInt64() & 0xFFFF);
                if (ev == WM_LBUTTONUP) _w?.BringToFront();
                else if (ev is WM_RBUTTONUP or WM_CONTEXTMENU) ShowMenu(hwnd);
            }
            catch (Exception ex) { App.Log("Zasobnik: " + ex); }
            return IntPtr.Zero;
        }
        if (msg == _taskbarCreated && _taskbarCreated != 0) Add(); // Eksplorator uruchomił się ponownie
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>Własne menu GibCorda (Ui/TrayMenu) zamiast szarego menu Windows.</summary>
    static void ShowMenu(IntPtr hwnd)
    {
        GetCursorPos(out var p);
        SetForegroundWindow(hwnd);
        if (_w is { } w) w.DispatcherQueue.TryEnqueue(() =>
        {
            try { Ui.TrayMenu.Show(w, p.X, p.Y); }
            catch (Exception ex) { App.Log("Menu zasobnika: " + ex.Message); }
        });
    }

    /// <summary>Zrzut w CI: menu otwarte jak po prawym kliku przy zegarze (prawy dolny róg ekranu).</summary>
    public static void DemoMenu(MainWindow w)
    {
        var a = Microsoft.UI.Windowing.DisplayArea.Primary.WorkArea;
        Ui.TrayMenu.Show(w, a.X + a.Width - 120, a.Y + a.Height - 4);
    }

    /// <summary>Napis do menu: „nieprzeczytane: 3” albo null.</summary>
    public static string? UnreadText => _unread ? _tip.Replace("GibCord — ", "") : null;

    public static void SetUnread(bool unread, int n = 0)
    {
        if (!_added || (_unread == unread && !unread)) return;
        _unread = unread;
        _tip = unread ? $"GibCord — nieprzeczytane: {n}" : "GibCord";
        var d = Data();
        Shell_NotifyIconW(NIM_MODIFY, ref d);
    }

    /// <summary>6.9.1: inna ikona aplikacji — podmiana w zasobniku (stara znika dopiero, gdy nowa się wczytała).</summary>
    public static void ReloadIcons()
    {
        if (_w is null) return;
        IntPtr a = LoadIco(AppIcon.TrayFile), b = LoadIco(AppIcon.TrayUnreadFile);
        if (a == IntPtr.Zero || b == IntPtr.Zero) { App.Log("Zasobnik: nie ma pliku ikony " + AppIcon.Id); if (a != IntPtr.Zero) DestroyIcon(a); if (b != IntPtr.Zero) DestroyIcon(b); return; }
        IntPtr oldA = _icon, oldB = _iconUnread;
        _icon = a; _iconUnread = b;
        if (_added) { var d = Data(); Shell_NotifyIconW(NIM_MODIFY, ref d); }
        if (oldA != IntPtr.Zero) DestroyIcon(oldA);
        if (oldB != IntPtr.Zero) DestroyIcon(oldB);
    }

    public static void Dispose()
    {
        if (_w is null) return;
        try
        {
            if (_added) { var d = Data(); Shell_NotifyIconW(NIM_DELETE, ref d); }
            if (_proc is not null) RemoveWindowSubclass(_w.Hwnd, _proc, (UIntPtr)17);
            if (_icon != IntPtr.Zero) DestroyIcon(_icon);
            if (_iconUnread != IntPtr.Zero) DestroyIcon(_iconUnread);
        }
        catch { }
        _added = false;
    }
}

/// <summary>Aktualizacje z wydań na GitHubie (Velopack): pobiera w tle, pyta o ponowne uruchomienie.</summary>
public static class Updater
{
    public const string Repo = "https://github.com/LuisBoon/gibcord-windows";
    static UpdateManager? _mgr;
    static UpdateInfo? _ready;

    public static string Version
    {
        get
        {
            try { if (_mgr?.CurrentVersion is { } v) return v.ToString(); } catch { }
            var a = typeof(App).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
            var s = a.Length > 0 ? ((System.Reflection.AssemblyInformationalVersionAttribute)a[0]).InformationalVersion : "6.0.0";
            var plus = s.IndexOf('+');
            return plus > 0 ? s[..plus] : s;
        }
    }

    public static bool IsInstalled { get { try { return _mgr?.IsInstalled == true; } catch { return false; } } }
    /// <summary>Beta albo kompilacja testowa (wersja z „-”, np. 6.0.0-beta.10, 6.0.0-ci.42) — wtedy znaczek „beta”.</summary>
    public static bool IsPrerelease => Version.Contains('-');

    public static async Task Run(Action<string> onReady)
    {
        try
        {
            // Wersja zwykła (6.0.0, 6.0.1…) dostaje tylko zwykłe wydania; beta — także kolejne bety (i zwykłe, gdy są nowsze).
            _mgr ??= NewManager();
            if (!_mgr.IsInstalled) return;
            while (true)
            {
                await Check(onReady);
                if (_ready is not null) return;
                await Task.Delay(TimeSpan.FromHours(3));
            }
        }
        catch (Exception ex) { App.Log("Aktualizacje: " + ex.Message); }
    }

    /// <summary>Wersja zwykła dostaje tylko zwykłe wydania; beta (albo 6.7: włączone „Wersje testowe”) — także bety.</summary>
    static UpdateManager NewManager() => new(new GithubSource(Repo, null, prerelease: IsPrerelease || App.Prefs.BetaUpdates));

    /// <summary>6.7: przełącznik „Wersje testowe (beta)” — następne sprawdzenie bierze pod uwagę bety (albo już nie).</summary>
    public static void SetBeta(bool on)
    {
        lock (typeof(Updater))
        {
            if (_checking is { IsCompleted: false } || _ready is not null) return; // trwa pobieranie albo czeka gotowa wersja — zmiana od następnego uruchomienia
            try { if (_mgr is not null) _mgr = NewManager(); } catch (Exception ex) { App.Log("Aktualizacje: " + ex.Message); }
        }
        App.Log($"Aktualizacje: wersje testowe {(on ? "włączone" : "wyłączone")}");
    }

    static Task<string?>? _checking;

    /// <summary>
    /// Sprawdzenie i pobranie aktualizacji. Jedno naraz: sprawdzanie w tle (start, co 3 h) i przycisk w ustawieniach czekają
    /// na to samo pobieranie — wcześniej szły równolegle, zapisywały ten sam plik i kończyły się „pliki aplikacji są zajęte”.
    /// </summary>
    public static Task<string?> Check(Action<string> onReady)
    {
        if (_ready is not null) { onReady(_ready.TargetFullRelease.Version.ToString()); return Task.FromResult<string?>(null); } // już pobrana — tylko „Uruchom ponownie”
        lock (typeof(Updater))
        {
            if (_checking is { IsCompleted: false } running) return running;
            return _checking = CheckOnce(onReady);
        }
    }

    static async Task<string?> CheckOnce(Action<string> onReady)
    {
        if (_mgr is null || !_mgr.IsInstalled) return "Aktualizacje działają po instalacji z instalatora";
        try
        {
            var u = await _mgr.CheckForUpdatesAsync();
            if (u is null) return null;
            try { await _mgr.DownloadUpdatesAsync(u); }
            catch (IOException ex) when (ex is not System.Net.Http.HttpIOException)
            {
                // plik chwilowo zablokowany (np. antywirus sprawdza świeżo pobraną paczkę) — jeszcze raz po chwili
                App.Log("Aktualizacje: plik zajęty, druga próba za 3 s — " + ex.Message);
                await Task.Delay(3000);
                await _mgr.DownloadUpdatesAsync(u);
            }
            _ready = u;
            onReady(u.TargetFullRelease.Version.ToString());
            return null;
        }
        catch (Exception ex) { App.Log("Sprawdzanie aktualizacji: " + ex); ErrorReport.Send("aktualizacja", ex.GetType().Name + ": " + ex.Message, ex.ToString()); return "Nie udało się pobrać aktualizacji: " + Why(ex); }
    }

    /// <summary>Zrozumiała przyczyna błędu aktualizacji (szuka też w wyjątkach wewnętrznych).</summary>
    static string Why(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            switch (e)
            {
                case System.Net.Http.HttpIOException: // zerwane połączenie w trakcie pobierania (to też IOException — nie „zajęte pliki”)
                    return "połączenie z GitHubem zerwało się w trakcie pobierania. Spróbuj jeszcze raz.";
                case HttpRequestException h when h.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests:
                    return "GitHub chwilowo ogranicza sprawdzanie aktualizacji. Spróbuj za godzinę albo pobierz instalator ze strony gibcord.pl.";
                case HttpRequestException:
                    return "brak połączenia z GitHubem. Sprawdź internet i spróbuj jeszcze raz.";
                case TaskCanceledException or TimeoutException:
                    return "GitHub nie odpowiada. Spróbuj za chwilę.";
                case UnauthorizedAccessException:
                    return "brak dostępu do folderu aplikacji. Zainstaluj GibCorda instalatorem ze strony gibcord.pl.";
                case IOException when (e.HResult & 0xFFFF) is 0x70 or 0x27: // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL — niezależnie od języka Windowsa
                    return "za mało miejsca na dysku.";
                case IOException:
                    return "pliki aplikacji są zajęte. Zamknij wszystkie okna GibCorda (także ikonę przy zegarze) i spróbuj ponownie.";
            }
        return ex.Message;
    }

    /// <summary>Inne okna GibCorda z tego samego folderu (np. drugie uruchomienie z --server) trzymają pliki — zamknij je przed podmianą.</summary>
    static void CloseOtherInstances()
    {
        try
        {
            var me = Environment.ProcessId;
            var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            var parent = (Path.GetDirectoryName(dir) ?? dir).TrimEnd('\\') + "\\"; // …\GibCord6\ (obejmuje current\ i stare wersje; ukośnik — bez folderów-sąsiadów „GibCord6xyz”)
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("GibCord"))
            {
                if (p.Id == me) continue;
                try
                {
                    var path = p.MainModule?.FileName;
                    if (path is not null && path.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); App.Log("Aktualizacja: zamknięto inne okno GibCorda (pid " + p.Id + ")"); }
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>Czy aplikacja jest zainstalowana instalatorem (tylko wtedy działa aktualizacja przy starcie).</summary>
    public static bool CanUpdate
    {
        get
        {
            try { _mgr ??= new UpdateManager(new GithubSource(Repo, null, prerelease: IsPrerelease)); return _mgr.IsInstalled; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Aktualizacja przy starcie (jak w Discordzie): pobrana wcześniej — od razu instalacja; inaczej krótkie sprawdzenie (najwyżej 5 s),
    /// a gdy jest nowa wersja — pobranie z postępem i uruchomienie już nowej. False = zwykły start (brak nowej wersji, brak sieci,
    /// GitHub wolny — wtedy sprawdzenie w tle i tak ruszy po starcie). <paramref name="status"/> wołane z dowolnego wątku.
    /// </summary>
    public static async Task<bool> StartupUpdate(Action<string, int?> status)
    {
        try
        {
            if (!CanUpdate || _mgr is null) return false;
            if (_mgr.UpdatePendingRestart is { } pending)
            {
                status("Instalowanie nowej wersji…", null);
                App.Log("Aktualizacja przy starcie: instalacja pobranej wcześniej " + pending.Version);
                CloseOtherInstances();
                CrashWatch.Clean(); // 6.10.2: restart z aktualizacją to zwykłe zamknięcie
                _mgr.ApplyUpdatesAndRestart(pending, Program.Args);
                return true;
            }
            var check = _mgr.CheckForUpdatesAsync();
            if (await Task.WhenAny(check, Task.Delay(5000)) != check) { App.Log("Aktualizacja przy starcie: GitHub nie odpowiada w 5 s — zwykły start"); return false; }
            var u = await check;
            if (u is null) return false;
            var v = u.TargetFullRelease.Version.ToString();
            App.Log("Aktualizacja przy starcie: pobieranie " + v);
            status($"Pobieranie GibCorda {v}…", 0);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            await _mgr.DownloadUpdatesAsync(u, p => status($"Pobieranie GibCorda {v}…", p), cts.Token);
            _ready = u;
            status($"Uruchamianie GibCorda {v}…", null);
            CloseOtherInstances();
            CrashWatch.Clean();
            _mgr.ApplyUpdatesAndRestart(u.TargetFullRelease, Program.Args);
            return true;
        }
        catch (Exception ex) { CrashWatch.Resume(); App.Log("Aktualizacja przy starcie: " + ex.Message); return false; }
    }

    /// <summary>Instaluje pobraną aktualizację i uruchamia aplikację od nowa. Zwraca komunikat błędu albo null.</summary>
    public static string? Restart()
    {
        if (_mgr is null || _ready is null) return "Najpierw sprawdź aktualizacje.";
        try
        {
            CloseOtherInstances();
            CrashWatch.Clean();
            _mgr.ApplyUpdatesAndRestart(_ready.TargetFullRelease);
            return null;
        }
        catch (Exception ex) { CrashWatch.Resume(); App.Log("Restart z aktualizacją: " + ex); ErrorReport.Send("aktualizacja", ex.GetType().Name + ": " + ex.Message, ex.ToString()); return "Nie udało się zainstalować aktualizacji: " + Why(ex); }
    }
}
