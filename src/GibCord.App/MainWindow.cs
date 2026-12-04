using System.Runtime.InteropServices.WindowsRuntime;
using GibCord.App.Ui;
using GibCord.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace GibCord.App;

/// <summary>Jedyne okno GibCorda: własny pasek tytułu, logowanie albo główny widok, zasobnik, powiadomienia.</summary>
public sealed class MainWindow : Window
{
    public GibCordClient Client { get; private set; } = null!;
    /// <summary>Mikrofon, głośniki i „naciśnij, aby mówić” dla rozmów (poza trybem pokazowym).</summary>
    public VoiceHost? Voice { get; private set; }
    /// <summary>Transmisja ekranu (Windows.Graphics.Capture).</summary>
    public ScreenShare? Screen { get; private set; }
    public Camera? Cam { get; private set; }
    Presence? _presence;
    /// <summary>Wykrywanie gier i muzyki (ustawienia pokazują wykrytą grę i własną listę).</summary>
    public Presence? Presence => _presence;
    GameOverlay? _overlay;
    public IntPtr Hwnd { get; }
    public DispatcherQueue Dq { get; }
    readonly Grid _root;
    readonly Grid _host = new();
    public TitleBarView TitleBar { get; }
    Shell? _shell;
    bool _quitting;
    int _lastUnread = -1;

    public MainWindow()
    {
        Dq = DispatcherQueue.GetForCurrentThread();
        Watchdog.Start(Dq);
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Title = "GibCord";
        ExtendsContentIntoTitleBar = true;
        try { AppWindow.SetIcon(AppIcon.Ico); } catch { }
        var tb = AppWindow.TitleBar;
        tb.PreferredHeightOption = TitleBarHeightOption.Standard;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        TitleButtonColors();
        ApplyMinSize();

        TitleBar = new TitleBarView(this);
        _root = new Grid { RequestedTheme = Theme.El }.Rows("32", "*");
        _backdrop = Theme.Backdrop().At(0, 0, rowSpan: 2);
        _root.Add(_backdrop, TitleBar.At(0), _host.At(1));
        Content = _root;
        ApplyBackdrop();
        SetTitleBar(TitleBar.DragArea);
        TitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        _root.Loaded += (_, _) => { if (_root.XamlRoot is { } xr) xr.Changed += (_, _) => { ApplyMinSize(); UpdateTitleBarRegions(); }; };

        RestoreBounds();
        Activated += (_, e) =>
        {
            var active = e.WindowActivationState != WindowActivationState.Deactivated;
            Client?.SetWindowActive(active);
            TitleBar.SetActive(active);
            NameShine.WindowActive(active); // 6.9.1: połysk nicków tylko w oknie na wierzchu
            if (active && Client is not null && Client.ActiveChannelId != 0) Toasts.ClearFor(Client.ActiveChannelId);
            Saver.Update();
        };
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidVisibilityChange) { Client?.SetVisible(AppWindow.IsVisible); _shell?.WindowVisible(AppWindow.IsVisible); }
            if (e.DidVisibilityChange || e.DidSizeChange || e.DidPositionChange) Saver.Update(); // schowane / zminimalizowane / przesunięte spod gry
        };
        AppWindow.Closing += (_, e) =>
        {
            SaveBounds();
            if (!_quitting && App.Prefs.CloseToTray && !Options.Demo && Tray.Available)
            {
                e.Cancel = true;
                AppWindow.Hide();
                Client?.SetWindowActive(false);
                Client?.SetVisible(false);
                _shell?.WindowVisible(false); // 6.4 szlif: gra w ukrytym oknie też śpi
                return;
            }
            Quit();
        };
    }

    /// <summary>CI (--clip-test --clip-out plik.mp4): 20 s bufora z ekranu, zapis 10 s, sprawdzenie długości, wyjście.</summary>
    async Task ClipTest()
    {
        try
        {
            var s = ScreenSources.Screens().FirstOrDefault();
            var item = s is null ? null : ScreenSources.ItemFor(s);
            App.Log("Klipy test: ekran " + (item is null ? "BRAK" : $"{item.Size.Width}×{item.Size.Height}"));
            var rec = item is null ? null : ClipRecorder.Start("Test", item, "720p60", true, Client);
            App.Log("Klipy test: bufor " + (rec is null ? "NIE RUSZYŁ" : "działa"));
            if (rec is not null)
            {
                for (var i = 0; i < 20; i++) { await Task.Delay(1000); if (i % 5 == 4) App.Log($"Klipy test: w buforze {rec.Buffered:0.#} s"); }
                var outPath = Path.GetFullPath(Options.Arg("--clip-out") ?? "klip.mp4");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var saved = await rec.Save(10, outPath);
                App.Log($"Klipy test: zapis {(saved is null ? "NIEUDANY: " + rec.LastError : "OK")} w {sw.ElapsedMilliseconds} ms");
                if (saved is not null)
                {
                    var clip = await Windows.Media.Editing.MediaClip.CreateFromFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(saved));
                    var vp = clip.GetVideoEncodingProperties();
                    App.Log($"Klipy test: plik {new FileInfo(saved).Length / 1024} KB, {clip.OriginalDuration.TotalSeconds:0.0} s, {vp.Width}×{vp.Height}, {vp.Bitrate / 1000} kb/s");
                }
                rec.Dispose();
                await Task.Delay(500);
            }
        }
        catch (Exception ex) { App.Log("Klipy test: BŁĄD " + ex); }
        App.Log("Klipy test: koniec");
        Environment.Exit(0);
    }

    /// <summary>
    /// 6.10 CI (--transmisja-test --koder auto|programowy|cpu [--awaria-po N] [--zawies-po N] [--e2ee]), lokalny LiveKit z GC_LK_URL/GC_LK_KEY/GC_LK_SECRET:
    /// Jan (ta aplikacja) nadaje cały ekran prawdziwą drogą ScreenShare (WGC → wybór kodera → LiveKit), Ola ogląda od początku, Ewa dołącza później
    /// (prośba o klatkę kluczową). „auto” na maszynie bez karty = zapas procesorem; „programowy” = cała droga karty z programowym koderem H.264
    /// Microsoftu (WARP); --awaria-po / --zawies-po = koder pada / milknie w trakcie → przejście na procesor bez przerywania transmisji.
    /// Wynik w dzienniku („Transmisja test: …”), kod wyjścia 0 = dobrze.
    /// </summary>
    async Task StreamTest()
    {
        var code = 3;
        var mode = Options.Arg("--koder") ?? "auto";
        int.TryParse(Options.Arg("--awaria-po"), out var failAfter);
        int.TryParse(Options.Arg("--zawies-po"), out var stallAfter);
        var expectFallback = failAfter > 0 || stallAfter > 0;
        var e2ee = Program.Args.Contains("--e2ee");
        var notSending = Program.Args.Contains("--nie-wysyla"); // 6.10.1: LiveKit odrzuca ramki — ścieżka ma się sama opublikować od nowa // rozmowa szyfrowana: Jan, Ola i Ewa z kluczem rozmowy, Kuba z innym (ma nic nie zobaczyć)
        var callKey = e2ee ? new Core.E2ee.E2eeKey(Core.E2ee.E2eeCrypto.NewCallKey(), 0) : null;
        DispatcherQueueTimer? anim = null;
        Core.Voice.VoiceEngine? ola = null, ewa = null, kuba = null;
        void Log(string m) => App.Log("Transmisja test: " + m);
        try
        {
            var url = Environment.GetEnvironmentVariable("GC_LK_URL") ?? "ws://127.0.0.1:7880";
            var key = Environment.GetEnvironmentVariable("GC_LK_KEY") ?? "devkey";
            var secret = Environment.GetEnvironmentVariable("GC_LK_SECRET") ?? "secret";
            ScreenShare.TestEncoder = mode;
            ScreenShare.TestNotSending = notSending;
            GpuEncoder.TestFailAfter = 0; GpuEncoder.TestStallAfter = 0; // awaria / zawieszenie uzbrajane po sprawdzeniu widzów (niżej)
            App.Prefs.StreamEncoder = mode == "cpu" ? "cpu" : "auto";
            App.Prefs.StreamGpuFailures = 0;
            var room = "tt-" + Random.Shared.Next(100000, 999999);
            string Token(string id, string name)
            {
                static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var head = B64(System.Text.Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
                var body = B64(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                {
                    ["iss"] = key, ["sub"] = id, ["name"] = name, ["nbf"] = now - 10, ["exp"] = now + 600,
                    ["video"] = new Dictionary<string, object> { ["room"] = room, ["roomJoin"] = true, ["canPublish"] = true, ["canSubscribe"] = true, ["canPublishData"] = true, ["canPublishSources"] = new[] { "microphone", "camera", "screen_share", "screen_share_audio" } },
                }));
                return head + "." + body + "." + B64(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes(head + "." + body)));
            }
            Core.Voice.VoiceMedia Media(string id, string name) => new(1, url, Token(id, name), room, id, e2ee);
            // ruch na ekranie: Windows.Graphics.Capture przysyła klatki tylko przy zmianie obrazu
            var box = new Border { Width = 360, Height = 200, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White) };
            box.Child = label;
            _host.Children.Add(box);
            var tick = 0;
            anim = Dq.CreateTimer();
            anim.Interval = TimeSpan.FromMilliseconds(33);
            anim.Tick += (_, _) => { tick++; box.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(tick * 7), (byte)(255 - tick * 3), (byte)(tick * 13))); label.Text = tick.ToString(); };
            anim.Start();

            Screen ??= new ScreenShare(Client!);
            StreamWatch.Init(Client!, Screen, Dq);
            await Client!.Voice.ConnectAsync(Media("51", "Jan"), 64, true, false, default, callKey);
            ola = new Core.Voice.VoiceEngine();
            await ola.ConnectAsync(Media("52", "Ola"), 64, true, false, default, callKey);
            ola.Watch(51);
            if (e2ee)
            {
                kuba = new Core.Voice.VoiceEngine();
                await kuba.ConnectAsync(Media("54", "Kuba"), 64, true, false, default, new Core.E2ee.E2eeKey(Core.E2ee.E2eeCrypto.NewCallKey(), 0));
                kuba.Watch(51);
            }
            var src = ScreenSources.Screens().FirstOrDefault();
            var item = src is null ? null : ScreenSources.ItemFor(src);
            if (item is null) throw new Exception("brak ekranu do przechwycenia");
            var err = await Screen.Start(item, 30, "720p", false);
            if (err is not null) throw new Exception("start transmisji: " + err);
            var first = Screen.Encoder;
            Log($"start — koder: {first?.Path} ({first?.Impl ?? "-"}, hw={first?.Hw}), powód: {first?.Reason ?? "-"}, ekran {item.Size.Width}×{item.Size.Height}");

            static async Task<long> Frames(Core.Voice.VoiceEngine v, long uid, int want, int ms, Func<bool>? stop = null)
            {
                long seen = 0, got = 0; var end = Environment.TickCount64 + ms;
                while (Environment.TickCount64 < end && got < want && stop?.Invoke() != true)
                {
                    var f = v.Feeds.FirstOrDefault(x => x.Screen && x.UserId == uid);
                    if (f is not null && f.TryCopy(ref seen, (_, _, _) => { }, 160, 90)) got++;
                    await Task.Delay(20);
                }
                return got;
            }
            var olaFrames = await Frames(ola, 51, 40, 20000);
            ewa = new Core.Voice.VoiceEngine();
            await ewa.ConnectAsync(Media("53", "Ewa"), 64, true, false, default, callKey);
            ewa.Watch(51);
            var ewaFrames = await Frames(ewa, 51, 15, 15000);
            var stats = await Client.Voice.ScreenStats();
            var sample = stats is null ? null : Core.Voice.StreamProbe.Read(stats, true);
            Log($"Ola: {olaFrames} klatek, Ewa (później): {ewaFrames} klatek, LiveKit: {sample?.Impl} {sample?.W}×{sample?.H}, {Screen.GpuStats()}");
            var ok = olaFrames >= 40 && ewaFrames >= 15;
            if (notSending)
            {
                Log($"ścieżka, której LiveKit nie wysyłał: publikacje od nowa {Screen.Republishes}, nadawca teraz: {await Client.Voice.ScreenSendDiag()}");
                if (Screen.Republishes < 1) { Log("BŁĄD: nie wykryto, że LiveKit nie wysyła obrazu"); ok = false; }
            }
            if (e2ee)
            {
                var kubaFrames = await Frames(kuba!, 51, 1, 3000);
                Log($"rozmowa szyfrowana: Jan {Client.Voice.Encrypted}, Kuba (inny klucz): {kubaFrames} klatek, stan {kuba!.CryptStateOf(51)}");
                if (!Client.Voice.Encrypted || kubaFrames > 0) { Log("BŁĄD: szyfrowanie nie działa (Kuba z innym kluczem widzi obraz albo rozmowa nie jest szyfrowana)"); ok = false; }
            }
            long after = 0;
            if (expectFallback)
            {
                // koder „pada” / milknie N ramek po tym, jak Ola i Ewa już widziały obraz z karty
                var outs = Screen.GpuOutputs;
                if (failAfter > 0) GpuEncoder.TestFailAfter = (int)outs + failAfter;
                if (stallAfter > 0) GpuEncoder.TestStallAfter = (int)outs + stallAfter;
                Log($"uzbrojone: {(failAfter > 0 ? "awaria" : "zawieszenie")} po ramce {outs + Math.Max(failAfter, stallAfter)}");
                var end = Environment.TickCount64 + 20000;
                while (Environment.TickCount64 < end && Screen.Encoder?.Fallback != true) await Task.Delay(100);
                var fb = Screen.Encoder;
                Log($"po awarii — koder: {fb?.Path}, zapas: {fb?.Fallback}, powód: {fb?.Reason}");
                after = await Frames(ola, 51, 30, 20000);
                var stats2 = await Client.Voice.ScreenStats();
                var s2 = stats2 is null ? null : Core.Voice.StreamProbe.Read(stats2, true);
                Log($"po przejściu na procesor Ola: {after} klatek, LiveKit: {s2?.Impl} {s2?.W}×{s2?.H}");
                ok = ok && fb is { Fallback: true, Gpu: false } && after >= 30 && s2?.Impl != "LiveKit pre-encoded passthrough";
            }
            var final = Screen.Encoder;
            var wantGpu = mode == "programowy";
            if (wantGpu && first?.Gpu != true) { Log("BŁĄD: miał kodować koder Media Foundation, a koduje procesor"); ok = false; }
            if (mode == "cpu" && first?.Gpu != false) { Log("BŁĄD: ustawienie „Zawsze procesor” nie działa"); ok = false; }
            if (mode == "auto") Log(first?.Gpu == true ? "UWAGA: na tej maszynie jest sprzętowy koder H.264 — koduje karta" : $"zapas procesorem działa ({first?.Reason})");
            if (wantGpu && !expectFallback && sample?.Impl != "LiveKit pre-encoded passthrough") { Log("BŁĄD: LiveKit nie dostaje gotowego H.264"); ok = false; }
            await Task.Delay(2500); // raport czujnika transmisji (co 2 s) do dziennika
            Log((ok ? "OK" : "BŁĄD") + $" (tryb {mode}{(e2ee ? ", szyfrowana" : "")}{(notSending ? ", nie wysyła" : "")}{(failAfter > 0 ? $", awaria po {failAfter}" : "")}{(stallAfter > 0 ? $", zawieszenie po {stallAfter}" : "")}, koniec: {final?.Path})");
            code = ok ? 0 : 3;
        }
        catch (Exception ex) { Log("BŁĄD " + ex); }
        try
        {
            anim?.Stop();
            Screen?.Stop(silent: true);
            if (ewa is not null) await ewa.DisposeAsync();
            if (kuba is not null) await kuba.DisposeAsync();
            if (ola is not null) await ola.DisposeAsync();
            await Client!.Voice.DisconnectAsync();
            await Task.Delay(800);
        }
        catch { }
        App.Log("Transmisja test: koniec");
        Environment.Exit(code);
    }

    /// <summary>6.8: czy tłumienie szumów AI (rnnoise.dll) działa — raz na uruchomienie do dziennika; bez biblioteki aplikacja zostaje przy „Zwykła”.</summary>
    static void LogNoiseAi() => Task.Run(() =>
    {
        var o = App.Prefs.Voice;
        App.Log(GibCord.Core.Voice.Rnnoise.Available
            ? $"Tłumienie szumów AI: RNNoise gotowe · tryb: {GibCord.Core.Voice.VoiceOptions.NoiseName(o.NoiseChoice)}"
            : $"Tłumienie szumów AI niedostępne ({GibCord.Core.Voice.Rnnoise.LoadError}) — działa „Zwykła” (wybrany tryb: {GibCord.Core.Voice.VoiceOptions.NoiseName(o.NoiseChoice)})");
    });

    public void Start()
    {
        LogNoiseAi();
        if (Options.Demo)
        {
            Client = Demo.CreateClient(UiRun);
            Client.Voice.Options = App.Prefs.Voice;
            // 6.10.2 CI (--wylaczone gpuEncode,videoPlayer): funkcje „wyłączone przez administratora” bez serwera — zrzuty ustawień i starego odtwarzacza
            if (Options.Arg("--wylaczone") is { } off) foreach (var n in off.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Client.DemoOff.Add(n);
            if (Options.View == "overlay") _overlay = new GameOverlay(Client, Dq, () => true); // obraz nakładki zapisuje się obok zrzutu
            if (Options.View is "accounts" or "loginacc")
                Accounts.Demo = [(new AccountInfo { Id = 7, Username = "bonkus", Name = "bonkus", Color = "#ffd27a" }, 3), (new AccountInfo { Id = 8, Username = "gibek_test", Name = "Gibek (test)", Color = "#9fe3d5" }, 0)];
            if (Options.View is "login" or "loginacc" or "winterlogin" or "loginmail" or "register") ShowLogin(null);
            else if (Options.View == "updating") { var (t, b) = ShowUpdating(); t.Text = "Pobieranie GibCorda 6.0.9…"; b.IsIndeterminate = false; b.Value = 42; } // zrzut ekranu aktualizacji przy starcie
            else ShowShell();
            Activate();
            if (Program.Args.Contains("--clip-test")) { _ = ClipTest(); return; } // 6.2: CI — nagranie ekranu i zapis klipu
            if (Program.Args.Contains("--transmisja-test")) { _ = StreamTest(); return; } // 6.10: CI — transmisja przez lokalny LiveKit
            if (Options.Arg("--awaria-test") is { } crashTest) { _ = CrashWatch.DemoTest(crashTest); return; } // 6.10.2: CI — awaria i raport z Dziennika zdarzeń
            if (Options.View == "clipedit" && Options.Arg("--clip-file") is { } cf && CurrentShell is { } csh) Ui.ClipEditor.Show(csh, Path.GetFullPath(cf));
            if (Options.Screenshot is { } path) _ = Screenshot(path);
            // CI (--pomiar): koszt GibCorda w grze (okno obok) i pod grą na pełnym ekranie — poziom oszczędzania na sztywno
            Saver.Forced = Options.Measure switch { "gra" => Saver.Level.Background, "zasloniete" => Saver.Level.Asleep, _ => null };
            Saver.Init(this, Dq, () => false);
            if (Options.Measure == "schowane") _ = MeasurePrep();
            return;
        }
        // aktualizacja przy starcie (jak w Discordzie): Gibek + „Sprawdzanie aktualizacji…”, przy nowej wersji pobranie i uruchomienie nowej
        if (!Options.OtherServer && Updater.CanUpdate)
        {
            try
            {
                // małe okienko na środku ekranu (przy autostarcie bez okienka — sprawdzenie po cichu); główne okno pojawi się po nim
                var splash = Options.Hidden ? null : new UpdateSplash();
                splash?.Activate();
                _ = GateThenStart(splash);
                return;
            }
            catch (Exception ex) { App.Log("Okienko aktualizacji: " + ex.Message); } // cokolwiek pójdzie nie tak — zwykły start
        }
        StartApp();
    }

    /// <summary>Zrzut CI: treść okienka aktualizacji w głównym oknie.</summary>
    (TextBlock Text, ProgressBar Bar) ShowUpdating()
    {
        var (root, text, bar) = UpdateSplash.Build(112);
        _host.Children.Clear();
        _host.Children.Add(root);
        TitleBar.SetShellMode(false);
        return (text, bar);
    }

    async Task GateThenStart(UpdateSplash? splash)
    {
        var updating = false;
        try
        {
            updating = await Updater.StartupUpdate((msg, pct) => Dq.TryEnqueue(() => splash?.Set(msg, pct)));
        }
        catch (Exception ex) { App.Log("Aktualizacja przy starcie: " + ex.Message); }
        if (updating) return; // aplikacja zaraz uruchomi się od nowa w nowej wersji
        StartApp();
        splash?.Finish(); // po pokazaniu głównego okna — bez chwili, w której nie ma żadnego okna
    }

    /// <summary>Właściwy start: klient, usługi, logowanie albo okno główne.</summary>
    void StartApp()
    {
        // kilka kont: pamięć podręczna każdego konta osobno (stary katalog „pamiec” należy do ostatniego konta)
        var lastId = App.Prefs.LastUserId;
        try { if (lastId > 0 && Directory.Exists(Accounts.CachePath(0)) && !Directory.Exists(Accounts.CachePath(lastId))) Directory.Move(Accounts.CachePath(0), Accounts.CachePath(lastId)); } catch { }
        Client = new GibCordClient(new Uri(Options.Server), new DpapiTokenStore(Accounts.ActiveTokenPath), new DiskCache(Accounts.CachePath(lastId)), UiRun) { Prefs = App.Prefs };
        Accounts.Background.Ui = UiRun;
        Accounts.Background.Notify += OnBackgroundNotify;
        Accounts.Background.UnreadChanged += () => Dq.TryEnqueue(() => { _lastUnread = -1; UpdateUnread(); _shell?.RefreshAccounts(); });
        Toasts.OpenClip = path => Dq.TryEnqueue(() => { BringToFront(); if (CurrentShell is { } sh) Ui.ClipEditor.Show(sh, path); });
        Toasts.OpenAccount = (acc, cid) => Dq.TryEnqueue(async () => { BringToFront(); await SwitchAccount(acc); if (cid != 0) OpenFromNotification(cid); });
        Client.Voice.Options = App.Prefs.Voice;
        Client.E2eeKeys = new DpapiE2eeKeyStore(App.DataDir); // 6.4: klucz urządzenia do szyfrowanych rozmów — zaszyfrowany kluczem konta Windows
        Client.Diag += msg => App.Log(msg);
        Screen = new ScreenShare(Client);
        Cam = new Camera(Client);
        Voice = new VoiceHost(Client, Dq, Screen, Cam);
        _presence = new Presence(Client);
        _presence.Changed += () => Dq.TryEnqueue(Saver.Update); // gra wystartowała / skończyła się
        _overlay = new GameOverlay(Client, Dq, () => _presence.InGame);
        _keys = new GlobalKeys(Client);
        _clips?.Dispose();
        _clips = new ClipCtl(this, Client, _presence); // 6.2: klipy z gry
        Client.SessionEnded += why => ShowLogin(why);
        Client.EmailGateRequired += ShowEmailGate;
        // wzmianka na kanale (albo w wątku), który właśnie czytasz w aktywnym oknie — od razu „widziana”, bez czerwonej kropki
        Client.Mentioned += m => Inbox.AddMention(m, Client.Store,
            seen: Client.WindowActive && (m.ThreadId is long mt ? Client.ActiveThreadId == mt : Client.ActiveChannelId == m.ChannelId));
        // skrzynka jest osobna dla każdego konta — wczytujemy ją, gdy znamy „ja”
        Client.Store.Changed += c =>
        {
            var me = Client.Store.Me.Id;
            if (c.Kind is not ChangeKind.All || me == 0 || me == Inbox.For) return;
            // inne konto niż poprzednio na tym komputerze → szkice i ostatnie kanały tamtego konta odkładamy (kilka kont)
            if (App.Prefs.LastUserId != me)
            {
                App.Prefs.SwapAccount(App.Prefs.LastUserId, me);
                App.Prefs.Save();
                Client.UseCache(new DiskCache(Accounts.CachePath(me)));
            }
            Accounts.Remember(Client.Store.Me);
            Accounts.Background.Stop(me);
            try { File.Delete(Accounts.TokenPath(me)); } catch { } // zalogowano się od nowa na konto, które czekało w tle
            foreach (var o in Accounts.Others(me)) Accounts.Background.Start(o.Id, new Uri(Options.Server));
            _shell?.RefreshAccounts();
            Inbox.Load(me);
            CrashWatch.CheckPrevious(); // 6.10.2: awaria natywna poprzedniego uruchomienia (Dziennik zdarzeń Windows) — przed SendSaved (ta sama awaria .NET raz)
            ErrorReport.SendSaved(); // raport z poprzedniego uruchomienia (awaria albo zabite zawieszone okno)
        };
        // 6.7: po wczytaniu stanu — powitanie po anulowaniu usuwania konta, okno regulaminu dla kont sprzed 6.7
        Client.Store.Changed += c => { if (c.Kind is ChangeKind.All && Client.Store.Me.Id != 0) PrivacyUi.OnState(_shell); };
        // przypomnienia „przypomnij mi o tej wiadomości”
        var remindTimer = Dq.CreateTimer();
        remindTimer.Interval = TimeSpan.FromSeconds(20);
        remindTimer.Tick += (_, _) =>
        {
            // opis statusu z terminem („wyczyść po godzinie”)
            if (App.Prefs.StatusClearAt > 0 && Format.NowMs() >= App.Prefs.StatusClearAt && Client.Store.Loaded && Client.Status == GatewayStatus.Connected && !_clearingStatus)
            {
                if ((Client.Store.Me.CustomStatus ?? "") != App.Prefs.StatusClearText)
                {
                    // opis zmieniono w międzyczasie (np. na telefonie) — nie ruszamy go
                    App.Prefs.StatusClearAt = 0; App.Prefs.StatusClearText = ""; App.Prefs.Save();
                }
                else
                {
                    _clearingStatus = true;
                    _ = ClearStatus();
                }
            }
            foreach (var r in Inbox.TakeDue())
            {
                var key = r.ThreadId is long t ? -t : r.ChannelId;
                Toasts.Show("⏰ Przypomnienie · " + r.Where, $"{Client.Store.NameOf(r.AuthorId)}: {r.Text}", key, "rem" + r.MessageId);
                _shell?.Info("⏰ Przypomnienie: " + (r.Text.Length > 80 ? r.Text[..80] + "…" : r.Text));
            }
        };
        remindTimer.Start();
        Client.Birthday += uid =>
        {
            var me = uid == Client.Store.Me.Id;
            var name = Client.Store.U(uid)?.Name ?? "Ktoś";
            var text = me ? "Wszystkiego najlepszego od całego GibCorda! 🎂" : $"{name} ma dziś urodziny 🎂 — złóż życzenia!";
            if (App.Prefs.Notifications) Toasts.Show(me ? "🎉 Sto lat!" : "🎂 Urodziny", text, 0, "bd" + uid);
            _shell?.Info(text);
        };
        Client.ReportCreated += r =>
        {
            var auto = r.Str("reason") == "automod";
            var srv = r.Long("serverId") is long sid ? Client.Store.ServerById(sid)?.Name : null;
            var title = auto ? "Automoderacja zatrzymała wiadomość" : "Nowe zgłoszenie";
            if (App.Prefs.Notifications) Toasts.Show(title, srv ?? "Rozmowa prywatna", 0, "rep" + r.Long("id"));
            _shell?.Info($"🚩 {title}{(srv is null ? "" : " · " + srv)} — zajrzyj do ustawień serwera → Zgłoszenia");
        };
        Client.EventReminder += (e, mins) =>
        {
            var srv = Client.Store.ServerById(e.ServerId)?.Name ?? "";
            var title = mins > 0 ? $"Za {mins} min: {e.Name}" : $"Zaczyna się: {e.Name}";
            if (App.Prefs.Notifications) Toasts.Show(title, srv, e.ChannelId ?? 0, "ev" + e.Id);
            _shell?.Info("📅 " + title);
        };
        Client.Notify += OnNotify;
        Client.FriendRequest += u => { if (App.Prefs.Notifications) Toasts.Show("Zaproszenie do znajomych", $"{u.Name} chce dodać Cię do znajomych", 0, "fr" + u.Id); };
        Client.Store.Changed += c => { if (c.Kind is ChangeKind.All or ChangeKind.Me) Dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncThemeFromAccount); };
        Client.SeasonChanged += SyncThemeFromAccount; // 6.9.1: przyszło /api/info — wiadomo, czy serwer zna nowe motywy
        Client.FeaturesChanged += () => App.Log("Wyłączniki z serwera: " + (Client.Info?.OffList is { Length: > 0 } off ? "wyłączone " + off : "wszystko włączone")); // 6.10.2
        Client.Store.Changed += c => { if (c.Kind is ChangeKind.All or ChangeKind.Reads or ChangeKind.Dms or ChangeKind.MessageAdded or ChangeKind.Notify or ChangeKind.Servers) UpdateUnread(); };

        Toasts.Reply = (key, text) => Dq.TryEnqueue(async () =>
        {
            if (key < 0) await Client.EnsureThread(-key);
            var err = await Client.Send(key, text);
            if (err is not null) Toasts.Show("Nie wysłano odpowiedzi", err, key, "err" + key);
            else Client.MarkRead(key);
        });
        Toasts.MarkRead = key => Dq.TryEnqueue(() => { Client.MarkRead(key); Toasts.ClearFor(key); });
        Toasts.Init(OpenFromNotification);
        DeepLink.Register();
        Tray.Init(this);
        Saver.Init(this, Dq, () => _presence?.InGame == true);
        HandleLaunchActivation(AppInstance.GetCurrent().GetActivatedEventArgs());
        AppInstance.GetCurrent().Activated += (_, e) => Dq.TryEnqueue(() => { BringToFront(); HandleLaunchActivation(e); });

        if (Client.HasToken) { ShowShell(); _ = Client.Start(); }
        else if (Handoff.Pending() is { } code) _ = LoginFromHandoff(code);
        else ShowLogin(null);
        if (Options.Hidden && Client.HasToken) Client.SetVisible(false); else Activate();
        _ = Updater.Run(v => _shell?.ShowUpdate(v));
        Migration.AfterStart(() => Client?.HasToken == true && Client.VoiceChannelId == 0); // 25.11.2026: skróty po przesiadce; starą aplikację usuwamy dopiero po zalogowaniu, poza rozmową
        StreamWatch.Init(Client!, Screen, Dq);                     // 25.11.2026: czujnik cięcia transmisji
    }

    /// <summary>Przesiadka ze starej aplikacji: logowanie kodem zostawionym przez nią na dysku.</summary>
    async Task LoginFromHandoff(string code)
    {
        try
        {
            var r = await Client.RedeemHandoff(code);
            if (r.Token is not null) { App.Log("Przesiadka: zalogowano kodem ze starej aplikacji"); ShowShell(); _ = Client.Start(); return; }
        }
        catch (Exception ex) { App.Log("Przesiadka: " + ex.Message); }
        ShowLogin("Witaj w nowym GibCordzie! Zaloguj się raz jeszcze — kolejne razy już nie trzeba.");
    }

    public void UiRun(Action a)
    {
        if (Dq.HasThreadAccess) a();
        else Dq.TryEnqueue(() => a());
    }

    // ───────────────────────── widoki ─────────────────────────

    public void ShowLogin(string? message, long backTo = 0)
    {
        DropCover();
        Inbox.Unload(); // przypomnienia poprzedniego konta nie mogą wyskoczyć po wylogowaniu
        _shell?.Detach();
        _shell = null;
        _host.Children.Clear();
        _host.Children.Add(new LoginPage(this, message, backTo));
        TitleBar.SetShellMode(false);
        UpdateUnread();
    }

    /// <summary>Pełny ekran (transmisja) — tytuł i ramka okna znikają, Esc wraca.</summary>
    public void SetFullScreen(bool on)
    {
        try
        {
            AppWindow.SetPresenter(on ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen : Microsoft.UI.Windowing.AppWindowPresenterKind.Overlapped);
            if (!on) ApplyMinSize();
        }
        catch (Exception ex) { App.Log("Pełny ekran: " + ex.Message); }
        TitleBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    FrameworkElement? _cover;
    Action? _coverDropped;

    /// <summary>
    /// 6.10: warstwa nad całym oknem (film z czatu na pełnym ekranie) — przykrywa też pasek tytułu, okno przechodzi na cały ekran.
    /// null zdejmuje warstwę (pełny ekran zostaje, jeśli włączyła go transmisja). <paramref name="dropped"/>: przebudowa okna ją zamyka.
    /// </summary>
    public void SetCover(FrameworkElement? layer, Action? dropped = null)
    {
        if (_cover is not null) _root.Children.Remove(_cover);
        _cover = layer;
        _coverDropped = layer is null ? null : dropped;
        if (layer is not null)
        {
            Grid.SetRow(layer, 0);
            Grid.SetRowSpan(layer, 2);
            Canvas.SetZIndex(layer, 1000);
            _root.Children.Add(layer);
        }
        SetFullScreen(layer is not null || _shell?.FocusMode == true);
    }

    /// <summary>Nowy widok (motyw, inne konto, wylogowanie): film wraca z pełnego ekranu na swoje miejsce.</summary>
    void DropCover()
    {
        if (_coverDropped is { } d) { _coverDropped = null; try { d(); } catch (Exception ex) { App.Log("Pełny ekran filmu: " + ex.Message); } }
        if (_cover is not null) SetCover(null);
    }

    Grid _backdrop;

    /// <summary>Szkło Windows (pkt 1 szlifu): Mica na Windows 11, akryl na Windows 10, inaczej zwykłe tło motywu.</summary>
    void ApplyBackdrop()
    {
        try
        {
            SystemBackdrop = !Theme.GlassOn ? null : Theme.GlassKind == "mica"
                ? new Microsoft.UI.Xaml.Media.MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt }
                : new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
        }
        catch (Exception ex) { App.Log("Szkło Windows: " + ex.Message); SystemBackdrop = null; }
    }

    /// <summary>Włącza/wyłącza szkło Windows: tło okna i odcień motywu od razu, bez przebudowy widoków.</summary>
    public void SetGlass(bool on)
    {
        App.Prefs.WindowsGlass = on;
        App.Prefs.Save();
        ApplyBackdrop();
        var nb = Theme.Backdrop().At(0, 0, rowSpan: 2);
        var i = _root.Children.IndexOf(_backdrop);
        if (i >= 0) _root.Children[i] = nb; else _root.Children.Insert(0, nb);
        _backdrop = nb;
        Motion.FadeIn(nb, 300);
    }

    /// <summary>Przyciski okna Windows (–, □, ✕) w kolorach motywu.</summary>
    void TitleButtonColors()
    {
        var tb = AppWindow.TitleBar;
        tb.ButtonForegroundColor = tb.ButtonHoverForegroundColor = tb.ButtonPressedForegroundColor = Theme.FgC;
        var c = Theme.FgC;
        tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(0x99, c.R, c.G, c.B);
        tb.ButtonHoverBackgroundColor = U.W(.1).Color;
        tb.ButtonPressedBackgroundColor = U.W(.2).Color;
    }

    /// <summary>
    /// Zmiana motywu: nowe kolory, nowe tło i przebudowa widoków (stan i rozmowa zostają). Nieznane id = „glass”, tylko na tym komputerze.
    /// 6.9.1: nic się nie przebudowuje, gdy wynik jest taki sam — wcześniej nieznany motyw z konta (np. z nowszej strony) przebudowywał okno
    /// przy każdej zmianie mojego profilu.
    /// </summary>
    public void ApplyTheme(string name, CustomTheme? custom = null)
    {
        name = Themes.Normalize(name);
        custom ??= Theme.Custom;
        if (!Themes.Differs(Theme.Name, Theme.Custom, name, custom)) { RememberTheme(name, custom); return; }
        Theme.Apply(name, custom);
        RememberTheme(name, custom);
        _root.RequestedTheme = Theme.El;
        try { TitleButtonColors(); } catch (Exception ex) { App.Log("Pasek tytułu: " + ex.Message); }
        var nb = Theme.Backdrop().At(0, 0, rowSpan: 2);
        var i = _root.Children.IndexOf(_backdrop);
        if (i >= 0) _root.Children[i] = nb; else _root.Children.Insert(0, nb);
        _backdrop = nb;
        if (_shell is not null)
        {
            var reopen = _shell.SettingsOpen;
            ShowShell();
            if (reopen) Dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _shell?.ShowSettings("app"));
        }
    }

    static void RememberTheme(string name, CustomTheme custom)
    {
        Theme.Custom = custom; // także gdy działa inny motyw — kafelek „Własny” pokazuje kolory z konta
        var p = App.Prefs;
        if (p.Theme == name && p.ThemeAc == custom.Ac && p.ThemeBg == custom.Bg) return;
        (p.Theme, p.ThemeAc, p.ThemeBg) = (name, custom.Ac, custom.Bg);
        p.Save();
    }

    /// <summary>
    /// Motyw i ikona z konta (ustawione na stronie albo na innym urządzeniu). Tylko odczyt: konta stąd nie zmieniamy, także gdy motywu nie znamy.
    /// </summary>
    void SyncThemeFromAccount()
    {
        if (Client.Store.Me.Id == 0 || Themes.FromSettings(Client.Store.Me.Settings, Theme.Custom) is not { } look) return;
        bool? ready = Client.Info is null ? null : Client.ThemesReady; // null: jeszcze nie wiadomo, jaki to serwer — wrócimy tu po /api/info
        if (Themes.ToShow(look, ready) is { } id) ApplyTheme(id, look.Custom);
        if (ready == true && Client.Store.Me.Settings.Str("appIcon") is not null) AppIcon.Set(this, look.Icon);
    }

    GlobalKeys? _keys;
    ClipCtl? _clips;
    public GameOverlay? Overlay => _overlay;
    public GlobalKeys? Keys => _keys;

    public void ShowEmailGate()
    {
        _shell?.Detach();
        _shell = null;
        _host.Children.Clear();
        _host.Children.Add(new EmailGatePage(this));
        TitleBar.SetShellMode(false);
    }

    public void ShowShell()
    {
        DropCover();
        _shell?.Detach();
        _host.Children.Clear();
        _shell = new Shell(this);
        _host.Children.Add(_shell);
        App.Log("Widok główny: obsługi " + Client.HandlerCounts); // 6.9.2: po przebudowie liczby muszą zostać te same
        TitleBar.SetShellMode(true);
        UpdateTitleBarRegions();
    }

    /// <summary>Po zalogowaniu na stronie logowania.</summary>
    public void LoggedIn()
    {
        ShowShell();
        _ = Client.Start();
    }

    public Shell? CurrentShell => _shell;

    // ───────────────────────── powiadomienia i licznik ─────────────────────────

    void OnNotify(Message m)
    {
        Tones.Play("msg");
        if (!App.Prefs.Notifications) return;
        var s = Client.Store;
        if (ScreenOnAir)
        {
            // 6.7.1: widzowie transmisji (albo klip całego ekranu) nie mogą zobaczyć cudzych wiadomości — tylko kto napisał
            var who = s.NameOf(m.AuthorId, s.ServerOfChannel(m.ChannelId));
            Toasts.Show($"Nowa wiadomość od {who}", null, m.Key, "c" + m.Key, canReply: s.Can(m.ChannelId, Perm.SendMessages));
            _overlay?.Notify("GibCord", $"Nowa wiadomość od {who}");
        }
        else
        {
            Toasts.Show(s.NotificationTitle(m), s.PlainText(m), m.Key, "c" + m.Key, canReply: s.Can(m.ChannelId, Perm.SendMessages));
            _overlay?.Notify(s.NotificationTitle(m), s.PlainText(m)); // w grze pełnoekranowej dymek Windows się nie pokaże
        }
        if (Native.GetForegroundWindow() != Hwnd) Native.Flash(Hwnd);
    }

    /// <summary>6.7.1: trwa transmisja ekranu albo nagrywanie klipów z całego ekranu — dymki bez treści wiadomości.</summary>
    bool ScreenOnAir => Client.Voice.ScreenSharing || Screen?.Active == true || _clips?.RecordingScreen == true;

    /// <summary>Powiadomienie z konta w tle — z nazwą konta, kliknięcie przełącza konto.</summary>
    void OnBackgroundNotify(long acc, string title, string body, long key)
    {
        if (!App.Prefs.Notifications) return;
        var a = Accounts.List.FirstOrDefault(x => x.Id == acc);
        Tones.Play("msg");
        if (ScreenOnAir) // 6.7.1: w trakcie transmisji ekranu bez nadawcy i treści (tytuł z konta w tle ma też nazwę kanału)
            Toasts.Show(a?.Username is { } un ? $"Nowa wiadomość na koncie {un}" : "Nowa wiadomość na innym koncie", null, key, $"a{acc}c{key}", account: acc);
        else Toasts.Show($"{title} · konto {a?.Username ?? "inne"}", body, key, $"a{acc}c{key}", account: acc);
    }

    // ───────────────────────── kilka kont ─────────────────────────

    bool _switching;
    /// <summary>Przejście na inne zapisane konto: obecne idzie do tła (powiadomienia), tamto do okna.</summary>
    public async Task SwitchAccount(long id)
    {
        var cur = Client.Store.Me.Id;
        if (_switching || id == cur || id == 0) return;
        _switching = true;
        try
        {
            if (Voice is not null && Client.VoiceChannelId != 0) await Client.LeaveVoice();
            Accounts.Background.Stop(id);
            Accounts.Park(cur);
            if (!Accounts.Unpark(id)) { _shell?.Info("To konto trzeba zalogować ponownie.", true); Accounts.Forget(id); return; }
            Inbox.Unload();
            App.Prefs.SwapAccount(cur, id);
            App.Prefs.Save();
            ShowShell();
            await Client.SwitchTo(new DpapiTokenStore(Accounts.ActiveTokenPath), new DiskCache(Accounts.CachePath(id)));
            if (cur != 0) Accounts.Background.Start(cur, new Uri(Options.Server));
        }
        catch (Exception ex) { App.Log("Przełączanie konta: " + ex); _shell?.Info("Nie udało się przełączyć konta.", true); }
        finally { _switching = false; }
    }

    /// <summary>„Dodaj konto”: obecne konto idzie do tła, okno pokazuje logowanie (z powrotem do poprzedniego).</summary>
    public async Task AddAccount()
    {
        var cur = Client.Store.Me.Id;
        if (Voice is not null && Client.VoiceChannelId != 0) await Client.LeaveVoice();
        Accounts.Park(cur);
        try { File.Delete(Accounts.ActiveTokenPath); } catch { }
        App.Prefs.SwapAccount(cur, 0);
        App.Prefs.Save();
        Inbox.Unload();
        await Client.SwitchTo(new DpapiTokenStore(Accounts.ActiveTokenPath), null);
        if (cur != 0) Accounts.Background.Start(cur, new Uri(Options.Server));
        ShowLogin(null, backTo: cur);
    }

    /// <summary>Wylogowanie aktywnego konta; pozostałe konta zostają (ekran logowania pokaże je do wyboru).</summary>
    public async Task LogoutActive()
    {
        var me = Client.Store.Me.Id;
        await Client.Logout();
        if (me != 0) Accounts.Forget(me);
        App.Prefs.SwapAccount(me, 0);
        App.Prefs.PerAccount.Remove(me);
        App.Prefs.Save();
        ShowLogin(null);
    }

    /// <summary>Z ekranu logowania (dodawanie konta albo po wylogowaniu) — na zapisane konto.</summary>
    public async Task ResumeAccount(long id)
    {
        Accounts.Background.Stop(id);
        if (!Accounts.Unpark(id)) { Accounts.Forget(id); ShowLogin("To konto trzeba zalogować ponownie."); return; }
        App.Prefs.SwapAccount(App.Prefs.LastUserId, id);
        App.Prefs.Save();
        ShowShell();
        await Client.SwitchTo(new DpapiTokenStore(Accounts.ActiveTokenPath), new DiskCache(Accounts.CachePath(id)));
    }

    void OpenFromNotification(long cid) => Dq.TryEnqueue(() =>
    {
        BringToFront();
        if (cid == 0) _shell?.OpenFriends();
        else if (cid < 0) _shell?.OpenThread(-cid);
        else _shell?.OpenChannel(cid);
    });

    void HandleLaunchActivation(AppActivationArguments a)
    {
        try
        {
            if (a.Kind == ExtendedActivationKind.AppNotification && a.Data is AppNotificationActivatedEventArgs n && n.Arguments.TryGetValue("c", out var c) && long.TryParse(c, out var cid))
            {
                // aplikacja była zamknięta: odpowiedź z dymka / „Przeczytane” wykonujemy po starcie, bez pokazywania okna
                n.Arguments.TryGetValue("a", out var act);
                // powiadomienie z konta, które było w tle — najpierw przełącz konto
                if (n.Arguments.TryGetValue("acc", out var accs) && long.TryParse(accs, out var acc) && acc != 0)
                {
                    AfterLoad(async () => { if (Client.Store.Me.Id != acc) await SwitchAccount(acc); OpenFromNotification(cid); });
                    return;
                }
                if (act == "reply" && n.UserInput.TryGetValue("odp", out var text) && !string.IsNullOrWhiteSpace(text)) AfterLoad(async () =>
                {
                    if (cid < 0) await Client.EnsureThread(-cid);
                    var err = await Client.Send(cid, text);
                    if (err is not null) Toasts.Show("Nie wysłano odpowiedzi", err, cid, "err" + cid); else Client.MarkRead(cid);
                });
                else if (act == "read") AfterLoad(() => { Client.MarkRead(cid); return Task.CompletedTask; });
                else if (act != "reply") OpenFromNotification(cid);
            }
            else if (a.Kind == ExtendedActivationKind.Launch && a.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs la && DeepLink.Find(la.Arguments) is { } path)
                OpenPath(path);
            else if (a.Kind == ExtendedActivationKind.Protocol && a.Data is Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs pa && DeepLink.Parse(pa.Uri.AbsoluteUri) is { } path2)
                OpenPath(path2);
        }
        catch { }
    }

    /// <summary>Po wczytaniu stanu (zimny start z dymka) — najwyżej ~20 s czekania.</summary>
    bool _clearingStatus;

    async Task ClearStatus()
    {
        try
        {
            // termin kasujemy dopiero po udanym zapisie (po wybudzeniu sieci może jeszcze nie być — spróbujemy za 20 s)
            if (await Client.SetStatus(Client.Store.Me.Status, "") is null) { App.Prefs.StatusClearAt = 0; App.Prefs.StatusClearText = ""; App.Prefs.Save(); }
        }
        finally { _clearingStatus = false; }
    }

    void AfterLoad(Func<Task> a) => Dq.TryEnqueue(async () =>
    {
        for (var i = 0; i < 100 && (Client is null || !Client.Store.Loaded || Client.Status != GatewayStatus.Connected); i++) await Task.Delay(200);
        try { await a(); } catch (Exception ex) { App.Log("Akcja z powiadomienia: " + ex.Message); }
    });

    /// <summary>Ścieżka z linku gibcord:// (np. /kanal/1/2, /i/KOD) — otwierana jak link do GibCorda w czacie.</summary>
    void OpenPath(string path) => Dq.TryEnqueue(async () =>
    {
        BringToFront();
        for (var i = 0; i < 50 && (_shell is null || !Client.Store.Loaded); i++) await Task.Delay(200); // po starcie poczekaj na stan
        if (_shell is null || path == "/") return;
        Ui.Links.Open(_shell, new Uri(Client.Api.BaseUri, path.TrimStart('/')));
    });

    void UpdateUnread()
    {
        var s = Client?.Store;
        if (s is null || !s.Loaded) { Title = "GibCord"; Tray.SetUnread(false); return; }
        var n = s.Mentions.Where(kv => !s.ChannelMuted(kv.Key)).Sum(kv => kv.Value) + s.DmUnreadTotal();
        var all = n + Accounts.Background.UnreadTotal; // ikona i pasek zadań: wszystkie konta
        if (all == _lastUnread) return;
        _lastUnread = all;
        Title = n > 0 ? $"({n}) GibCord" : "GibCord";
        Tray.SetUnread(all > 0, all);
        Badge.Set(all);
    }

    // ───────────────────────── okno ─────────────────────────

    public void BringToFront()
    {
        if (!AppWindow.IsVisible) AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } op) op.Restore();
        Activate();
        Native.SetForegroundWindow(Hwnd);
    }

    /// <summary>CI (--pomiar schowane): po 5 s okno chowa się jak przy krzyżyku — potem skrypt mierzy pamięć i procesor.</summary>
    async Task MeasurePrep()
    {
        await Task.Delay(5000);
        AppWindow.Hide();
        Client?.SetWindowActive(false);
        Client?.SetVisible(false);
        _shell?.WindowVisible(false);
        App.Log("Pomiar: okno schowane");
    }

    public void Quit()
    {
        _quitting = true;
        Watchdog.Stop(); // zamykanie trwa chwilę — to nie zawieszenie
        CrashWatch.Clean(); // 6.10.2: zwykłe zamknięcie — przy następnym starcie bez szukania awarii
        SaveBounds();
        Tray.Dispose();
        Toasts.Unregister();
        _ = Client?.DisposeAsync();
        Application.Current.Exit();
    }

    void RestoreBounds()
    {
        var w = App.Prefs.Window;
        try
        {
            if (w is { Length: 5 } && w[2] >= 940 && w[3] >= 560)
            {
                var area = DisplayArea.GetFromRect(new RectInt32(w[0], w[1], w[2], w[3]), DisplayAreaFallback.Nearest).WorkArea;
                var x = Math.Clamp(w[0], area.X - w[2] + 120, area.X + area.Width - 120);
                var y = Math.Clamp(w[1], area.Y, area.Y + area.Height - 80);
                AppWindow.MoveAndResize(new RectInt32(x, y, w[2], w[3]));
                if (w[4] == 1 && AppWindow.Presenter is OverlappedPresenter op) op.Maximize();
                return;
            }
            var da = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var scale = Native.DpiScale(Hwnd);
            int ww = (int)Math.Min(1280 * scale, da.Width * .9), hh = (int)Math.Min(800 * scale, da.Height * .9);
            AppWindow.MoveAndResize(new RectInt32(da.X + (da.Width - ww) / 2, da.Y + (da.Height - hh) / 2, ww, hh));
        }
        catch { }
    }

    void SaveBounds()
    {
        try
        {
            if (AppWindow.Presenter is not OverlappedPresenter op) return;
            var max = op.State == OverlappedPresenterState.Maximized;
            if (op.State == OverlappedPresenterState.Minimized) return;
            var p = AppWindow.Position; var sz = AppWindow.Size;
            App.Prefs.Window = max && App.Prefs.Window is { Length: 5 } old ? [old[0], old[1], old[2], old[3], 1] : [p.X, p.Y, sz.Width, sz.Height, max ? 1 : 0];
            App.Prefs.Save();
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetDpiForWindow(nint hwnd);
    double _minScale;

    /// <summary>
    /// Najmniejszy rozmiar okna: 860 × 560 punktów ekranu po skalowaniu Windows. Wcześniej było 940 pikseli fizycznych —
    /// przy skalowaniu 125–150% okno dawało się zwęzić do ~630 punktów i pole pisania czy nagłówek wyjeżdżały za krawędź.
    /// </summary>
    void ApplyMinSize()
    {
        try
        {
            var scale = Math.Max(1, GetDpiForWindow(Hwnd) / 96.0);
            if (Math.Abs(scale - _minScale) < .01) return;
            _minScale = scale;
            if (AppWindow.Presenter is OverlappedPresenter op) { op.PreferredMinimumWidth = (int)Math.Ceiling(860 * scale); op.PreferredMinimumHeight = (int)Math.Ceiling(560 * scale); }
        }
        catch (Exception ex) { App.Log("Rozmiar okna: " + ex.Message); }
    }

    /// <summary>Przyciski i wyszukiwarka na pasku tytułu muszą przyjmować kliknięcia (reszta paska przesuwa okno).</summary>
    public void UpdateTitleBarRegions()
    {
        try
        {
            if (TitleBar.XamlRoot is null) return;
            var scale = TitleBar.XamlRoot.RasterizationScale;
            var rects = TitleBar.Interactive().Where(e => e.Visibility == Visibility.Visible && e.ActualWidth > 0).Select(e =>
            {
                var r = e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
                return new RectInt32((int)(r.X * scale), (int)(r.Y * scale), (int)(r.Width * scale), (int)(r.Height * scale));
            }).ToArray();
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, rects);
        }
        catch { }
    }

    /// <summary>Zrzut okna do pliku PNG (CI: sprawdzenie wyglądu bez Windowsa pod ręką).</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, int data, nint extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ClientToScreen(nint hwnd, ref System.Drawing.Point p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);

    /// <summary>CI: kursor na środek listy wiadomości, 3 ząbki kółka w górę, ile pikseli przewinęło.</summary>
    async Task<double> WheelProbe(ChatView ch)
    {
        try
        {
            var el = ch.ListArea;
            var scale = el.XamlRoot?.RasterizationScale ?? 1;
            var c = el.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(el.ActualWidth / 2, el.ActualHeight / 2));
            var p = new System.Drawing.Point((int)(c.X * scale), (int)(c.Y * scale));
            ClientToScreen(Hwnd, ref p);
            SetForegroundWindow(Hwnd);
            SetCursorPos(p.X, p.Y);
            await Task.Delay(300);
            var before = ch.ScrollOffset;
            for (var i = 0; i < 3; i++) { mouse_event(0x0800, 0, 0, 120, 0); await Task.Delay(60); }
            await Task.Delay(1000);
            var moved = before - ch.ScrollOffset;
            for (var i = 0; i < 3; i++) { mouse_event(0x0800, 0, 0, -120, 0); await Task.Delay(60); } // z powrotem na dół
            await Task.Delay(1000);
            return moved;
        }
        catch (Exception ex) { App.Log("Kółko: " + ex.Message); return -1; }
    }

    /// <summary>
    /// CI: przewijanie kółkiem w dół, klatka po klatce. Zapisuje, czy lista się cofała (podskakiwanie), największy skok w jednej klatce,
    /// najdłuższą przerwę między klatkami (zacięcie), ile razy lista sama skoczyła na dół i jak daleko od dołu skończyła.
    /// </summary>
    async Task<string> WheelDownProbe(ChatView ch, double fromBottom, int ticks)
    {
        try
        {
            var el = ch.ListArea;
            var scale = el.XamlRoot?.RasterizationScale ?? 1;
            var c = el.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(el.ActualWidth / 2, el.ActualHeight / 2));
            var p = new System.Drawing.Point((int)(c.X * scale), (int)(c.Y * scale));
            ClientToScreen(Hwnd, ref p);
            SetForegroundWindow(Hwnd);
            SetCursorPos(p.X, p.Y);
            if (fromBottom > 0) { ch.DemoScrollTo(Math.Max(0, ch.ScrollMax - fromBottom)); await Task.Delay(900); }
            var jumps0 = ch.BottomJumps;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var s = new List<(long T, double Off, double Max, Dictionary<long, double> Vis)>();
            var times = new List<(double Rt, double Sw)>();
            EventHandler<object> h = (_, e) =>
            {
                s.Add((sw.ElapsedMilliseconds, ch.ScrollOffset, ch.ScrollMax, ch.DemoVisible()));
                times.Add((e is Microsoft.UI.Xaml.Media.RenderingEventArgs r ? r.RenderingTime.TotalMilliseconds : -1, sw.Elapsed.TotalMilliseconds));
            };
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += h;
            for (var i = 0; i < ticks; i++) { mouse_event(0x0800, 0, 0, -120, 0); await Task.Delay(55); }
            await Task.Delay(1300);
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= h;
            // ruch na ekranie: o ile przesunęły się wiadomości widoczne w obu klatkach (mediana); dodatni = treść jedzie w górę (przewijanie w dół)
            int back = 0, ext = 0, big = 0, lost = 0; double backMax = 0, fwdMax = 0, gap = 0, offBackMax = 0;
            var trace = new System.Text.StringBuilder();
            var steps = new List<double>();
            for (var i = 1; i < s.Count; i++)
            {
                gap = Math.Max(gap, s[i].T - s[i - 1].T);
                if (Math.Abs(s[i].Max - s[i - 1].Max) > 0.5) ext++;
                offBackMax = Math.Max(offBackMax, s[i - 1].Off - s[i].Off);
                var common = s[i].Vis.Keys.Where(s[i - 1].Vis.ContainsKey).Select(k => s[i - 1].Vis[k] - s[i].Vis[k]).OrderBy(x => x).ToList();
                if (common.Count == 0) { lost++; continue; }
                var d = common[common.Count / 2];
                if (d < -0.5) { back++; backMax = Math.Max(backMax, -d); }
                if (d > 120) big++;
                fwdMax = Math.Max(fwdMax, d);
                if (Math.Abs(d) > 0.5) steps.Add(d);
                if (Math.Abs(d) > 0.5 && trace.Length < 700) trace.Append(d > 0 ? "+" : "").Append(Math.Round(d)).Append(' ');
            }
            var end = s.Count > 0 ? s[^1].Max - s[^1].Off : -1;
            // nierówność: średnia różnica między kolejnymi krokami w stosunku do średniego kroku (0 = idealnie równo)
            var dts = string.Join(" ", times.Skip(1).Take(40).Select((t, i) => $"{t.Rt - times[i].Rt:0.#}/{t.Sw - times[i].Sw:0.#}"));
            App.Log("Kółko — odstępy klatek ms (czas klatki/zegar): " + dts);
            var jerk = steps.Count > 2 ? steps.Zip(steps.Skip(1), (a, b) => Math.Abs(b - a)).Average() / Math.Max(1, steps.Average(Math.Abs)) : 0;
            return $"klatek {s.Count}, NA EKRANIE: nierówność {jerk:0.00}, cofnięć {back} (max {backMax:0} px), skoków >120 px {big}, największy krok {fwdMax:0} px, klatek bez wspólnych wiadomości {lost}; " +
                $"przesunięcie listy w tył max {offBackMax:0} px, najdłuższa klatka {gap} ms, zmian wysokości listy {ext}, skoków na dół {ch.BottomJumps - jumps0}, na końcu od dołu {end:0} px | kroki na ekranie: {trace}";
        }
        catch (Exception ex) { return "błąd: " + ex.Message; }
    }

    async Task SavePng(UIElement target, string path)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(target);
        var pixels = await rtb.GetPixelsAsync();
        using var stream = new InMemoryRandomAccessStream();
        var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var dpi = 96 * _root.XamlRoot.RasterizationScale;
        enc.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)rtb.PixelWidth, (uint)rtb.PixelHeight, dpi, dpi, pixels.ToArray());
        await enc.FlushAsync();
        stream.Seek(0);
        var bytes = new byte[stream.Size];
        await stream.ReadAsync(bytes.AsBuffer(), (uint)stream.Size, InputStreamOptions.None);
        await File.WriteAllBytesAsync(path, bytes);
    }

    async Task Screenshot(string path)
    {
        try
        {
            await Task.Delay(Options.View is "switcher" or "profile" or "profil64" or "emoji" or "overlay" or "adminmail" or "imgedit" or "setprofil" or "profilserwer" or "wejsciewybor" ? 3500 : 2500);
            if (Options.WheelTest && _shell?.CurrentChat is { } wch)
            {
                var smooth = await WheelProbe(wch);
                App.Prefs.SmoothWheel = false;
                var plain = await WheelProbe(wch);
                App.Prefs.SmoothWheel = true;
                App.Log($"Kółko (3 ząbki w górę): z wygładzaniem {smooth:0} px, systemowe {plain:0} px, przewijalne {wch.ScrollMax:0} px");
                // podskakiwanie przy przewijaniu w dół: na samym dole (dalej w dół) i z ~2500 px nad dołem do końca
                App.Log("Kółko z 600 px nad dołem (dojazd i dalej w dół): " + await WheelDownProbe(wch, 600, 10));
                App.Log("Kółko w dół do końca (wygładzone): " + await WheelDownProbe(wch, 2500, 24));
                App.Prefs.SmoothWheel = false;
                App.Log("Kółko w dół do końca (systemowe): " + await WheelDownProbe(wch, 2500, 24));
                App.Prefs.SmoothWheel = true;
            }
            if (Options.ForceMotion && _shell is { } msh)
            {
                // CI: przejście na inny kanał (zaznaczenie przesuwa się, lista wjeżdża) i panel osób; potem zapis, ile animacji ruszyło
                msh.DemoMotion();
                await Task.Delay(400);
                msh.ToggleMembers();
                await Task.Delay(1500);
                App.Log($"Ruch: wystartowało animacji: {Ui.Motion.Started}");
            }
            if (Options.View == "switcher") _shell?.OpenSwitcher();
            if (Options.View is "profile" or "profil64" or "kartaserwer") _shell?.ShowProfileDemo();
            if (Options.View == "e2eekod" && _shell is { } esh) Ui.E2eeUi.ShowInfo(esh, esh.ChannelId); // 6.4: okienko z kodem bezpieczeństwa
            if (Options.View == "emoji") _shell?.ShowPickerDemo();
            if (Options.View == "przebudowy") // 6.9.2: próba wycieku — pięć przebudów widoku (zmiana motywu) i te same liczby podpiętych obsług
            {
                var przed = Client.HandlerCounts;
                for (var i = 0; i < 5; i++) { ApplyTheme(i % 2 == 0 ? "midnight" : "glass"); await Task.Delay(400); }
                var po = Client.HandlerCounts;
                App.Log(po == przed ? $"Przebudowy: OK ({po})" : $"Przebudowy: WYCIEK — przed {przed}, po 5 przebudowach {po}");
            }
            if (Options.View.StartsWith("film")) await Ui.MediaViews.DemoRun(Options.View); // 6.10: odtwarzacz filmów (włączenie, pauza, pełny ekran)
            if (Options.View == "menu") _shell?.DemoMenu();
            if (Options.View == "confirm") _shell?.DemoConfirm();
            if (Options.View == "screenpick" && _shell is { } sp) Ui.ScreenPicker.Show(sp);
            if (Options.View == "overlay" && _overlay is { } ov)
            {
                ov.DemoGame = true;
                ov.DemoSave = Path.Combine(Path.GetDirectoryName(path) ?? ".", "overlay-nakladka.png");
                ov.Notify("Ola · #ogólne · Ekipa Gibka", "wbijacie dziś na Minecrafta? 🎮");
                ov.Notify("Kuba", "zaraz będę, robię herbatę");
            }
            if (Options.View is "switcher" or "profile" or "profil64" or "kartaserwer" or "e2eekod" or "emoji" or "overlay" or "menu" or "confirm" or "screenpick" or "fields" or "dropdown" or "calendar" or "timepick" or "files" or "kanalszyfr" or "glos") await Task.Delay(2500);
            if (Options.View == "tray") { Tray.DemoMenu(this); await Task.Delay(1500); }
            // własne okienka leżą w samym oknie (wchodzą na zrzut z przyciemnieniem); menu i listy rozwijane — w warstwie wyskakujących
            UIElement target = _root;
            var popups = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot);
            if (Options.View == "menu" && popups.FirstOrDefault(p => p.Child is not null) is { Child: { } mc }) target = mc; // samo menu (dymki nie wchodzą na zrzut okna)
            if (Options.View == "tray" && Ui.TrayMenu.DemoRoot is { } tr) target = tr;
            await SavePng(target, path);
            // 6.10: obraz z odtwarzacza nie wchodzi na zrzut z RenderTargetBitmap — dodatkowo zrzut okna (PrintWindow) i ekranu w miejscu okna
            if (Options.View.StartsWith("film"))
            {
                App.Log("Film (zrzut okna): " + ScreenSources.SaveWindow(Hwnd, path.Replace(".png", "-okno.png"), fromScreen: false));
                App.Log("Film (zrzut ekranu): " + ScreenSources.SaveWindow(Hwnd, path.Replace(".png", "-ekran.png"), fromScreen: true));
            }
            // lista rozwijana / kalendarz / godzina: osobny zrzut samej karty (wyskakujące nie wchodzą na zrzut okna)
            if (Options.View is "dropdown" or "calendar" or "timepick" && popups.LastOrDefault(p => p.Child is Border) is { Child: { } pc })
                await SavePng(pc, path.Replace(".png", "-lista.png"));
        }
        catch (Exception ex) { await File.WriteAllTextAsync(path + ".blad.txt", ex.ToString()); }
        Quit();
    }
}
