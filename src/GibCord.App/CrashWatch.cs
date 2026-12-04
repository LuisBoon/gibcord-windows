using System.Runtime.InteropServices;
using GibCord.Core;
using Windows.Win32;
using Windows.Win32.Graphics.Dxgi;

namespace GibCord.App;

/// <summary>
/// 6.10.2: raporty awarii, których .NET nie widzi — gdy proces zabije sterownik karty, livekit_ffi albo Media Foundation, żaden kod .NET się
/// nie wykona. Dlatego: znacznik uruchomienia w katalogu danych (uruchomienie.json — „czysto: nie” od startu, „tak” przy zwykłym zamknięciu)
/// i przy następnym starcie, jeśli poprzednie skończyło się nieczysto, odczyt Dziennika zdarzeń Windows (Application, bez uprawnień
/// administratora): „Application Error” 1000 i „.NET Runtime” 1023/1025/1026 dla GibCord.exe od startu tamtego uruchomienia. Raport rodzaju „awaria”
/// idzie przez <see cref="ErrorReport"/> (ten sam Scrub, ten sam wyłącznik w ustawieniach, końcówka dziennika) z podpisem „moduł · kod”.
/// Znacznik pamięta też transmisję (czy szła, jakim koderem, karta, sterownik) i liczbę oglądanych transmisji. Bez tokenów, e-maili i treści wiadomości.
/// Bez wpisu w dzienniku (np. wyłączenie komputera, zabity proces) — nic nie wysyłamy.
/// </summary>
static partial class CrashWatch
{
    static string MarkerPath => Path.Combine(App.DataDir, "uruchomienie.json");
    static readonly object _lock = new();
    static RunMarker? _now;
    static RunMarker? _previous;
    static int _checked;

    static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    /// <summary>Tryb pokazowy (CI) bez znacznika — wiele krótkich uruchomień zabijanych przez skrypt; wyjątek: próba awarii.</summary>
    static bool Off => Options.Demo && Options.Arg("--awaria-test") is null;

    /// <summary>Start procesu (Program.Main, gdy to jedyna kopia GibCorda): poprzedni znacznik → czy skończyło się nieczysto; nowy znacznik.</summary>
    public static void Begin()
    {
        if (Off) return;
        try
        {
            Directory.CreateDirectory(App.DataDir);
            var prev = File.Exists(MarkerPath) ? RunMarker.Parse(File.ReadAllText(MarkerPath)) : null;
            if (prev is { Clean: false } && prev.Pid != Environment.ProcessId)
            {
                _previous = prev;
                App.Log($"Poprzednie uruchomienie ({prev.Version}) skończyło się nieczysto — po zalogowaniu sprawdzę Dziennik zdarzeń Windows");
            }
            var start = NowMs;
            try { start = new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).ToUnixTimeMilliseconds(); } catch { }
            lock (_lock) { _now = new RunMarker { Pid = Environment.ProcessId, Start = start, Version = Updater.Version, Updated = NowMs }; Write(); }
        }
        catch (Exception ex) { App.Log("Znacznik uruchomienia: " + ex.Message); }
    }

    /// <summary>Zwykłe zamknięcie (także restart z aktualizacją): „czysto”.</summary>
    public static void Clean() => Change(m => m with { Clean = true, Sending = false });
    /// <summary>Zamknięcie się nie udało (np. aktualizacja nie ruszyła) — dalej pilnujemy.</summary>
    public static void Resume() => Change(m => m with { Clean = false });

    /// <summary>Transmisja ekranu: czy idzie, czym koduje; <paramref name="phase"/> np. „karta (start)” — koder karty dopiero rusza.</summary>
    public static void Stream(StreamEncoderInfo? e, bool sending, string? phase = null) => Change(m => m with
    {
        Sending = sending,
        Encoder = phase ?? e?.Path ?? m.Encoder,
        EncoderImpl = e?.Impl ?? (phase is not null ? null : m.EncoderImpl),
        EncoderReason = e?.Reason,
        GpuVendor = e?.Vendor ?? (phase is not null ? null : m.GpuVendor),
        GpuName = e?.Adapter ?? (phase is not null ? null : m.GpuName),
        Driver = e?.Driver ?? (phase is not null ? null : m.Driver),
    });

    /// <summary>Czujnik transmisji (co 2 s): czy jestem w rozmowie i ile transmisji oglądam.</summary>
    public static void Watch(bool voice, int watching) => Change(m => m with { Voice = voice, Watching = watching });

    static void Change(Func<RunMarker, RunMarker> f)
    {
        if (Off) return;
        try
        {
            lock (_lock)
            {
                if (_now is not { } cur) return;
                var n = f(cur);
                if (n == cur) return;
                _now = n with { Updated = NowMs };
                Write();
            }
        }
        catch (Exception ex) { App.Log("Znacznik uruchomienia: " + ex.Message); }
    }

    static void Write()
    {
        if (_now is null) return;
        var tmp = MarkerPath + ".tmp";
        File.WriteAllText(tmp, _now.ToJson());
        File.Move(tmp, MarkerPath, true);
    }

    /// <summary>
    /// Po zalogowaniu (raz na uruchomienie): poprzednie uruchomienie skończyło się nieczysto → zdarzenia z Dziennika zdarzeń → raport „awaria”.
    /// Awaria .NET złapana już przez AppDomain (raport zapisany na później, ten sam przypadek) — bez drugiego raportu.
    /// </summary>
    public static void CheckPrevious()
    {
        if (Interlocked.Exchange(ref _checked, 1) == 1 || _previous is not { } prev) return;
        var pending = ErrorReport.PendingKind();
        var until = DateTimeOffset.FromUnixTimeMilliseconds(_now?.Start ?? NowMs);
        _ = Task.Run(() => Check(prev, until, pending));
    }

    static void Check(RunMarker prev, DateTimeOffset until, string? pendingKind)
    {
        try
        {
            var since = DateTimeOffset.FromUnixTimeMilliseconds(prev.Start);
            var all = Read(CrashEvents.Query(since.AddSeconds(-5)), 60);
            var events = CrashEvents.Mine(all, prev.Pid, since, until);
            App.Log($"Poprzednie uruchomienie (proces {prev.Pid}): w Dzienniku zdarzeń {all.Count} zdarzeń awarii GibCorda i innych, z tego tego uruchomienia: {events.Count}");
            if (events.Count == 0) return; // np. wyłączenie komputera albo zabity proces — nie ma czego zgłaszać
            if (pendingKind == "awaria" && events.All(e => e.Id is 1023 or 1025 or 1026 || e.Code is "e0434352"))
            {
                App.Log("Poprzednie uruchomienie: awarię .NET opisuje już raport zapisany przy awarii — bez drugiego raportu");
                return;
            }
            var r = CrashEvents.Describe(events, prev, GpuList());
            if (r is null) return;
            App.Log("Poprzednie uruchomienie: " + r.Message);
            ErrorReport.SendCrash(r, prev.Version);
        }
        catch (Exception ex) { App.Log("Sprawdzanie awarii poprzedniego uruchomienia: " + ex.Message); }
    }

    // ───────────────────────── Dziennik zdarzeń Windows (wevtapi, bez uprawnień administratora) ─────────────────────────

    const int EvtQueryChannelPath = 0x1, EvtQueryReverseDirection = 0x200, EvtRenderEventXml = 1;

    [LibraryImport("wevtapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr EvtQuery(IntPtr session, string path, string query, int flags);
    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EvtNext(IntPtr resultSet, int eventsSize, IntPtr* events, int timeout, int flags, out int returned);
    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EvtRender(IntPtr context, IntPtr fragment, int flags, int bufferSize, char* buffer, out int bufferUsed, out int propertyCount);
    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(IntPtr handle);

    /// <summary>Zdarzenia z kanału Application (od najnowszych), najwyżej <paramref name="max"/>; tylko 1000 i 102x, które da się odczytać.</summary>
    static unsafe List<CrashEvent> Read(string query, int max)
    {
        var list = new List<CrashEvent>();
        var q = EvtQuery(IntPtr.Zero, "Application", query, EvtQueryChannelPath | EvtQueryReverseDirection);
        if (q == IntPtr.Zero) { App.Log($"Dziennik zdarzeń: zapytanie się nie udało (błąd {Marshal.GetLastPInvokeError()})"); return list; }
        try
        {
            var h = stackalloc IntPtr[16];
            var seen = 0;
            while (seen < max && EvtNext(q, 16, h, 2000, 0, out var n) && n > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    try { seen++; if (Render(h[i]) is { } xml && CrashEvents.Parse(xml) is { } e) list.Add(e); }
                    catch { }
                    finally { EvtClose(h[i]); }
                }
            }
        }
        finally { EvtClose(q); }
        return list;
    }

    static unsafe string? Render(IntPtr ev)
    {
        EvtRender(IntPtr.Zero, ev, EvtRenderEventXml, 0, null, out var used, out _); // pierwsze wywołanie: ile miejsca (ERROR_INSUFFICIENT_BUFFER)
        if (used <= 0 || used > 4 << 20) return null;
        var buf = new char[used / 2 + 1];
        fixed (char* p = buf)
            if (!EvtRender(IntPtr.Zero, ev, EvtRenderEventXml, buf.Length * 2, p, out used, out _)) return null;
        var len = Math.Clamp(used / 2, 0, buf.Length);
        while (len > 0 && buf[len - 1] == '\0') len--;
        return new string(buf, 0, len);
    }

    // ───────────────────────── karty graficzne (DXGI): nazwa i wersja sterownika ─────────────────────────

    /// <summary>Karty graficzne komputera (bez programowych), np. „NVIDIA GeForce RTX 3060 (sterownik 31.0.15.3623)”.</summary>
    internal static unsafe List<string> GpuList()
    {
        var list = new List<string>();
        try
        {
            IDXGIFactory1* f = null;
            Com.Check(PInvoke.CreateDXGIFactory1(Com.Iid<IDXGIFactory1>(), (void**)&f), "DXGI");
            try
            {
                for (uint i = 0; i < 8; i++)
                {
                    IDXGIAdapter1* a = null;
                    try { f->EnumAdapters1(i, &a); } catch { break; } // DXGI_ERROR_NOT_FOUND = koniec listy
                    if (a is null) break;
                    try
                    {
                        var d = a->GetDesc1();
                        if (((uint)d.Flags & 2u) != 0 || d.VendorId == 0x1414) continue; // programowa (Microsoft Basic Render Driver, WARP)
                        var name = new string(d.Description.AsSpan()).TrimEnd('\0').Trim();
                        list.Add(DriverOf((IDXGIAdapter*)a) is { } drv ? $"{name} (sterownik {drv})" : name);
                    }
                    finally { a->Release(); }
                }
            }
            finally { f->Release(); }
        }
        catch (Exception ex) { App.Log("Karty graficzne: " + ex.Message); }
        return list;
    }

    /// <summary>Wersja sterownika karty (UMD) — DXGI podaje ją przy pytaniu o IDXGIDevice.</summary>
    internal static unsafe string? DriverOf(IDXGIAdapter* a)
    {
        try { long umd; a->CheckInterfaceSupport(Com.Iid<IDXGIDevice>(), &umd); return CrashEvents.DriverVersion(umd); }
        catch { return null; }
    }

    // ───────────────────────── próba w CI (--demo --awaria-test natywna|dotnet|sprawdz) ─────────────────────────

    [LibraryImport("ntdll.dll")]
    private static partial void RtlFillMemory(IntPtr destination, nuint length, byte fill);
    [LibraryImport("kernel32.dll")]
    private static partial IntPtr CreateThread(IntPtr attributes, nuint stackSize, IntPtr start, IntPtr parameter, uint flags, out uint threadId);

    /// <summary>
    /// CI: „natywna” — po chwili (z udawaną transmisją kartą w znaczniku) zapis pod adres 8 w ntdll.dll (jak awaria w sterowniku wołanym z .NET);
    /// „watek” — wątek bez .NET skacze pod zły adres (jak wątek sterownika albo biblioteki głosu); „dotnet” — Environment.FailFast;
    /// „sprawdz” — następne uruchomienie: odczyt dziennika i raport do dziennika aplikacji zamiast na serwer.
    /// </summary>
    public static async Task DemoTest(string what)
    {
        await Task.Delay(3000);
        switch (what)
        {
            case "natywna":
                Stream(new StreamEncoderInfo("karta", "MF: próba CI", true, "NVIDIA", null, "Karta próbna CI", Driver: "31.0.15.3623"), true);
                Watch(true, 1);
                App.Log("Awaria (próba CI): zapis pod zły adres w ntdll.dll");
                await Task.Delay(300);
                RtlFillMemory(8, 64, 0x41);
                break;
            case "watek":
                Stream(new StreamEncoderInfo("karta", "MF: próba CI", true, "NVIDIA", null, "Karta próbna CI", Driver: "31.0.15.3623"), true);
                App.Log("Awaria (próba CI): wątek bez .NET skacze pod zły adres");
                await Task.Delay(300);
                CreateThread(IntPtr.Zero, 0, 0x10, IntPtr.Zero, 0, out _);
                await Task.Delay(15000); // proces ginie wcześniej
                App.Log("Awaria (próba CI): wątek nie zabił procesu");
                Environment.Exit(3);
                break;
            case "dotnet":
                App.Log("Awaria (próba CI): Environment.FailFast");
                await Task.Delay(300);
                Environment.FailFast("Próba awarii GibCorda (CI)");
                break;
            case "sprawdz":
                ErrorReport.DryRun = true;
                _checked = 0;
                if (_previous is not { } prev) App.Log("Awaria (próba CI): poprzednie uruchomienie zakończyło się czysto");
                else
                {
                    var until = DateTimeOffset.FromUnixTimeMilliseconds(_now?.Start ?? NowMs);
                    await Task.Run(() => Check(prev, until, ErrorReport.PendingKind()));
                }
                await Task.Delay(500);
                App.Log("Awaria (próba CI): koniec");
                Clean();
                Environment.Exit(0);
                break;
        }
    }
}
