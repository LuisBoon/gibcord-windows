using GibCord.Core;
using GibCord.Core.Voice;
using Microsoft.UI.Dispatching;

namespace GibCord.App;

/// <summary>
/// 25.11.2026 czujnik cięcia transmisji w GibCordzie 6 (tak samo jak na stronie): co 2 s statystyki ekranu, który nadaję,
/// i ekranów, które oglądam. Gdy mój obraz zwalnia przez procesor albo łącze — podpowiedź z przyciskiem (720p / 30 kl/s).
/// Co 30 s krótkie podsumowanie na serwer (POST /api/diag/stream), żeby przy „tnie” było widać przyczynę.
/// Działa na wątku w tle (statystyki z biblioteki głosu), okno tylko pokazuje podpowiedź.
/// </summary>
static class StreamWatch
{
    static GibCordClient? _c;
    static ScreenShare? _screen;
    static DispatcherQueue? _dq;
    static Timer? _timer;
    static int _busy;
    static long _hintAt;
    static readonly Dictionary<string, StreamProbe> Probes = [];

    public static void Init(GibCordClient c, ScreenShare? screen, DispatcherQueue dq)
    {
        _c = c; _screen = screen; _dq = dq;
        _timer ??= new Timer(_ => _ = Tick(), null, 2000, 2000);
        if (screen is not null) screen.EncoderFellBack += FellBack;
    }

    /// <summary>
    /// 6.10: karta przestała kodować i transmisja przeszła na procesor — od razu osobny raport (serwer widzi każde przejście, także gdy koder
    /// padł na starcie i nie zdążył nic wysłać), a dotychczasowe statystyki zamykamy jako odcinek „karta”.
    /// </summary>
    static void FellBack(StreamEncoderInfo before, StreamEncoderInfo now)
    {
        var c = _c; if (c is null) return;
        _flushAs = before; // statystyki karty zamyka najbliższy obieg czujnika (ten sam wątek co zawsze)
        var d = new Dictionary<string, object?> { ["role"] = "send", ["codec"] = "h264", ["sec"] = 0, ["zdarzenie"] = "zapas" };
        foreach (var (k, v) in Extra(now)) d[k] = v;
        Report(c, d);
    }

    static StreamEncoderInfo? _flushAs;

    static async Task Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var c = _c; if (c is null) return;
            if (Interlocked.Exchange(ref _flushAs, null) is { } was && Probes.Remove("send", out var old)) Report(c, old.Flush(true, () => Extra(was)));
            var v = c.Voice;
            CrashWatch.Watch(v.State == VoiceState.Connected, v.State == VoiceState.Connected ? v.Watching.Count : 0); // 6.10.2: do raportu awarii
            var live = new HashSet<string>();
            if (v.State == VoiceState.Connected)
            {
                if (v.ScreenSharing) { live.Add("send"); await One(c, "send", null).ConfigureAwait(false); }
                foreach (var uid in v.Watching) { var k = "recv:" + uid; live.Add(k); await One(c, k, uid).ConfigureAwait(false); }
            }
            foreach (var k in Probes.Keys.Where(k => !live.Contains(k)).ToList())
            {
                Report(c, Probes[k].Flush(true, Extra));
                Probes.Remove(k);
            }
        }
        catch (Exception ex) { App.Log("Czujnik transmisji: " + ex.Message); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    static async Task One(GibCordClient c, string key, long? uid)
    {
        var stats = await c.Voice.ScreenStats(uid).ConfigureAwait(false);
        if (stats is null) return;
        var send = uid is null;
        var s = StreamProbe.Read(stats, send);
        if (s is null) return;
        var now = Environment.TickCount64;
        if (!Probes.TryGetValue(key, out var pr)) Probes[key] = pr = new StreamProbe(send, uid, now);
        var d = pr.Add(s, now, Extra, out var rep);
        if (rep is not null) Report(c, rep);
        if (send && d is not null) Hint(pr, now);
    }

    static Dictionary<string, object?> Extra() => Extra(_screen?.Encoder);

    /// <summary>
    /// Dopiski do raportu. 6.10: którą drogą koduje nadający — „koder”: karta / procesor, „koderPowod”: dlaczego procesor (ustawienie,
    /// szyfrowanie, brak-kodera, blad-startu, awaria…, strażnik: koder-stanal, brak-idr…), „zapas”: karta padła w trakcie. Przy karcie
    /// „impl” = nazwa kodera Media Foundation i „hw” (biblioteka LiveKit zgłasza tylko „pre-encoded passthrough”).
    /// </summary>
    static Dictionary<string, object?> Extra(StreamEncoderInfo? e)
    {
        var sc = _screen;
        var d = new Dictionary<string, object?>
        {
            ["app"] = "windows", ["version"] = Updater.Version, ["e2ee"] = _c?.Voice.Encrypted,
            ["res"] = sc?.Active == true ? sc.TargetHeight + "p" : null, ["target"] = sc?.Active == true ? sc.Fps : null,
        };
        if (e is null) return d;
        if (e.Encrypted) d["e2ee"] = true; // rozmowa szyfrowana przy starcie transmisji (po rozłączeniu Voice.Encrypted już nie powie)
        d["koder"] = e.Path;
        if (e.Reason is not null) d["koderPowod"] = e.Reason.Length > 160 ? e.Reason[..160] : e.Reason;
        if (e.Gpu) { d["impl"] = e.Impl; d["hw"] = e.Hw; }
        else if (e.Fallback) { d["zapas"] = true; d["kartaImpl"] = e.Impl; }
        if (e.Vendor is { Length: > 0 }) d["karta"] = e.Vendor;
        if (e.Adapter is { Length: > 0 }) d["kartaNazwa"] = e.Adapter.Length > 80 ? e.Adapter[..80] : e.Adapter;
        if (e.Driver is { Length: > 0 }) d["sterownik"] = e.Driver; // 6.10.2
        if (ScreenShare.GpuFailures is > 0 and var n) d["kartaAwarie"] = n;
        if (sc?.Republishes is > 0 and var rp) d["odnowieniaNadawcy"] = rp; // 6.10.1: ścieżka obrazu publikowana od nowa, bo LiveKit jej nie wysyłał
        return d;
    }

    static void Report(GibCordClient c, Dictionary<string, object?>? d)
    {
        if (d is null) return;
        // tryb pokazowy (CI): bez serwera — raport tylko do dziennika (próba transmisji sprawdza pola koder / koderPowod)
        if (Options.Demo) { if (Program.Args.Contains("--transmisja-test")) App.Log("Raport transmisji: " + System.Text.Json.JsonSerializer.Serialize(d)); return; }
        if (d.TryGetValue("peer", out var pe) && pe is long pu)
        {
            d["layer"] = c.Voice.ScreenLayer(pu); // 6.6.2: zamówiona warstwa (mały podgląd ≠ cięcie)
            if (c.Voice.ScreenRetries(pu) is > 0 and var ro) d["odnowienia"] = ro; // 6.10.1: subskrypcja od nowa, bo 4 s nie było obrazu
        }
        _ = Task.Run(async () => { try { await c.Api.PostJson("diag/stream", d).ConfigureAwait(false); } catch { } });
    }

    static void Hint(StreamProbe pr, long now)
    {
        var sc = _screen;
        if (sc is null || !sc.Active) return;
        if (now - pr.Since < 15_000 || now - _hintAt < 60_000) return; // bez pierwszych 15 s (łącze się rozpędza), najwyżej co minutę
        var tr = StreamProbe.Trouble(pr.Window, sc.Fps, sc.TargetHeight);
        if (tr is null) return;
        _hintAt = now;
        pr.MarkHint(tr.Reason);
        var lower = sc.LowerOption;
        var cpu = tr.Reason == "cpu";
        // 6.9.2: procesor nie nadąża (koder programowy) → od razu 720p, dalej w tych samych klatkach na sekundę. Zamiast cięcia u wszystkich
        // oglądających obraz jest płynny, trochę mniej ostry. Niżej (30 kl/s) już tylko na kliknięcie — klatki wybiera nadający.
        if (cpu && lower == "720p")
        {
            App.Log($"Czujnik transmisji: procesor nie nadąża ({tr.Fps} kl/s, {tr.H}p) — sam przełączam na 720p");
            _dq?.TryEnqueue(() =>
            {
                var ok = sc.Lower();
                App.Window?.CurrentShell?.Info(ok ? $"Komputer nie nadążał z transmisją — przełączyłem na 720p (dalej {sc.Fps} kl/s)" : "Nie udało się zmienić jakości transmisji", !ok);
            });
            return;
        }
        var title = cpu ? "Obraz zwalnia: procesor nie nadąża" : "Obraz zwalnia: łącze nie nadąża";
        var sub = tr.Slow ? $"Oglądający widzą ok. {tr.Fps} kl/s zamiast {sc.Fps}." : $"Obraz u oglądających jest mniej ostry ({tr.H}p).";
        if (lower is null) sub += cpu ? " Zamknij programy, których teraz nie potrzebujesz." : " Sprawdź, czy nikt w domu nie pobiera dużych plików.";
        var action = lower switch { "720p" => "Przełącz na 720p", "30fps" => "Przełącz na 30 kl/s", _ => null };
        App.Log($"Czujnik transmisji: {tr.Reason}, {tr.Fps} kl/s, {tr.H}p");
        _dq?.TryEnqueue(() => App.Window?.CurrentShell?.StreamHint(title, sub, action, action is null ? null : () =>
        {
            var ok = sc.Lower();
            App.Window?.CurrentShell?.Info(ok ? (lower == "720p" ? "Transmisja: 720p" : "Transmisja: 30 kl/s") : "Nie udało się zmienić jakości transmisji", !ok);
        }));
    }
}
