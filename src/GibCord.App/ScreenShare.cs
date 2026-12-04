using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using GibCord.Core;
using GibCord.Core.Voice;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace GibCord.App;

/// <summary>Urządzenie Direct3D dla przechwytywania ekranu (Windows.Graphics.Capture wymaga IDirect3DDevice).</summary>
static class Direct3D
{
    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, IntPtr software, uint flags, IntPtr featureLevels, uint numLevels, uint sdkVersion, out IntPtr device, out uint level, out IntPtr context);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    public static IDirect3DDevice Create()
    {
        const uint Hardware = 1, Warp = 5, BgraSupport = 0x20, SdkVersion = 7;
        var hr = D3D11CreateDevice(IntPtr.Zero, Hardware, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, out var dev, out _, out var ctx);
        if (hr < 0) hr = D3D11CreateDevice(IntPtr.Zero, Warp, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, out dev, out _, out ctx);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var iid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(dev, in iid, out var dxgi));
            try { return FromDxgi(dxgi); }
            finally { Marshal.Release(dxgi); }
        }
        finally { Marshal.Release(dev); if (ctx != IntPtr.Zero) Marshal.Release(ctx); }
    }

    /// <summary>6.10: urządzenie WinRT (dla puli klatek WGC) z istniejącego IDXGIDevice — to samo urządzenie co koder karty.</summary>
    public static IDirect3DDevice FromDxgi(IntPtr dxgiDevice)
    {
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var insp));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(insp); }
        finally { Marshal.Release(insp); }
    }
}

/// <summary>
/// 6.10: czym koduje transmisja — „karta” (gotowe H.264 z Media Foundation) albo „procesor” (OpenH264 w LiveKit), z powodem drogi procesorem
/// i znacznikiem, że karta zawiodła w trakcie (<see cref="Fallback"/>). Do raportu transmisji (StreamWatch), panelu rozmowy i ustawień.
/// </summary>
public sealed record StreamEncoderInfo(string Path, string? Impl, bool? Hw, string? Vendor, string? Reason, string? Adapter, bool Fallback = false, bool Encrypted = false, string? Driver = null)
{
    public bool Gpu => Path == "karta";
    public string Label => Gpu
        ? (Hw == false ? "koder programowy (próba)" : "karta graficzna" + (Vendor is { Length: > 0 } v ? $" ({v})" : ""))
        : "procesor";

    /// <summary>Powód drogi procesorem po polsku (ustawienia, panel rozmowy).</summary>
    public static string ReasonText(string? reason) => reason switch
    {
        null or "" or ScreenEncoderChoice.ReasonAuto => "zwykła droga",
        ScreenEncoderChoice.ReasonSetting => "ustawienie „Zawsze procesor”",
        ScreenEncoderChoice.ReasonFailures => "karta dwa razy zawiodła na tym komputerze",
        ScreenEncoderChoice.ReasonNoEncoder => "karta bez sprzętowego kodera H.264",
        ScreenEncoderChoice.ReasonInitFailed => "karta nie ruszyła",
        ScreenEncoderChoice.ReasonRemote => "administrator chwilowo wyłączył kodowanie kartą", // 6.10.2: wyłącznik z panelu
        var r when r.StartsWith(ScreenEncoderChoice.ReasonLongHeader) => "nagłówek ramki za długi do szyfrowania",
        _ => "karta przestała kodować w trakcie",
    };
}

/// <summary>
/// Transmisja ekranu albo okna: systemowe okienko wyboru (Windows.Graphics.Capture), klatki BGRA → serwer głosu.
/// Bez wstrzykiwania się w gry; działa z każdym oknem, które Windows pozwala nagrać.
/// 6.10: domyślnie koduje karta graficzna (GpuEncoder: tekstura → procesor wideo → sprzętowy koder H.264 → gotowe H.264 do LiveKit);
/// dzisiejsza droga procesorem zostaje bez zmian jako zapas — brak kodera, błąd startu, awaria albo zawieszenie w trakcie (strażnik),
/// ustawienie „Zawsze procesor”, dwie awarie na tym komputerze w tej wersji. Rozmowy szyfrowane też idą kartą (ramki po H264AnnexB.Prepare).
/// </summary>
public sealed class ScreenShare : IDisposable
{
    readonly GibCordClient _c;
    GraphicsCaptureItem? _item;
    Direct3D11CaptureFramePool? _pool;
    GraphicsCaptureSession? _session;
    IDirect3DDevice? _dev;
    Action<byte[], int, int>? _push;
    Windows.Graphics.SizeInt32 _size;
    long _last;
    int _frameMs = 33;
    int _busy;
    byte[] _buf = [];

    public bool Active => _session is not null;
    public string? Title => _item?.DisplayName;
    public event Action? Stopped;

    ScreenAudio? _audio;
    long _lastPreview;
    int _tw, _th;
    string _quality = "1080p";
    byte[] _scaled = [];

    // 6.10: droga kartą graficzną
    GpuDevice? _gdev;
    volatile GpuEncoder? _genc;
    volatile EncodedScreen? _sink;
    EncoderRate? _rate;
    EncoderWatchdog? _wd;
    Timer? _wdTimer;
    readonly H264Params _ps = new();
    long _fbAt, _resizeAt, _glast;
    volatile bool _reinitNow;
    int _gbusy, _switching; // _switching: trwa przejście na procesor (1)
    bool _toCpu => Volatile.Read(ref _switching) == 1;
    bool _bitrateWarned;
    static bool _noticeShown;

    /// <summary>6.10: czym koduje (albo kodowała) ostatnia transmisja — raport, panel rozmowy, ustawienia.</summary>
    public StreamEncoderInfo? Encoder { get; private set; }
    /// <summary>6.10: karta zawiodła i transmisja przeszła na procesor (wątek okna) — StreamWatch wysyła od razu raport.</summary>
    public event Action<StreamEncoderInfo, StreamEncoderInfo>? EncoderFellBack;
    /// <summary>CI (--transmisja-test): „programowy” = koder H.264 Microsoftu (procesor) na urządzeniu WARP zamiast karty.</summary>
    public static string? TestEncoder;
    /// <summary>CI (--nie-wysyla): ramki idą do LiveKit jako inny kodek — każda odrzucona; sprawdzenie wysyłania ma opublikować ścieżkę od nowa.</summary>
    public static bool TestNotSending;
    static bool TestSoftware => TestEncoder == "programowy";

    public ScreenShare(GibCordClient c) { _c = c; }

    /// <summary>Klatki na sekundę i wysokość obrazu, który teraz wysyłamy (czujnik cięcia).</summary>
    public int Fps => 1000 / Math.Max(1, _frameMs);
    public int TargetHeight => _session is null ? 0 : Fit(_size.Width, _size.Height, _quality).H;
    /// <summary>25.11.2026 czujnik cięcia: co można obniżyć bez ponownego wybierania okna — najpierw 720p, potem 30 kl/s.</summary>
    public string? LowerOption => _session is null ? null : _quality != "720p" ? "720p" : _frameMs < 30 ? "30fps" : null;
    public bool Lower()
    {
        switch (LowerOption)
        {
            // 6.10: przy karcie nowy koder w nowym rozmiarze / klatkach (przy następnej klatce z ekranu)
            case "720p": _quality = "720p"; _c.Voice.ScreenHeight = TargetHeight; _reinitNow = true; App.Log("Transmisja: 720p (podpowiedź czujnika)"); return true;
            case "30fps": _frameMs = 33; _reinitNow = true; App.Log("Transmisja: 30 kl/s (podpowiedź czujnika)"); return true;
            default: return false;
        }
    }
    public bool AudioActive => _audio?.Active == true;
    public long StartedAt { get; private set; }

    public static bool Supported { get { try { return GraphicsCaptureSession.IsSupported(); } catch { return false; } } }

    /// <summary>6.10: awarie karty na tym komputerze w tej wersji aplikacji (po dwóch — procesor do następnej wersji).</summary>
    public static int GpuFailures => GpuFailMemory.Count(App.Prefs.StreamGpuFailures, App.Prefs.StreamGpuFailVersion, Updater.Version);

    /// <summary>Start transmisji wybranego ekranu albo okna (własne okienko wyboru GibCorda). Zwraca komunikat błędu albo null.</summary>
    public async Task<string?> Start(GraphicsCaptureItem item, int fps = 30, string quality = "1080p", bool withAudio = false)
    {
        Stop(silent: true);
        try
        {
            _item = item;
            _size = item.Size;
            var (w, h) = Fit(item.Size.Width, item.Size.Height, quality);
            _tw = w; _th = h; _quality = quality;
            fps = Math.Clamp(fps, 5, 60);
            _frameMs = 1000 / fps;
            // 6.10: najpierw karta graficzna (gotowe H.264, także w rozmowach szyfrowanych); gdy nie wolno albo się nie da — dzisiejsza droga procesorem
            // 6.10.2: wyłącznik z panelu — /api/info starsze niż 15 s odświeżamy przed decyzją (czekamy najwyżej 1,5 s; trwającej transmisji nie ruszamy)
            if (ScreenEncoderChoice.Normalize(App.Prefs.StreamEncoder) == ScreenEncoderChoice.Auto) await _c.FreshInfo(15_000, 1500);
            var choice = ScreenEncoderChoice.Decide(App.Prefs.StreamEncoder, GpuFailures, _c.RemoteOff(GibCordClient.SwitchGpuEncode));
            if (choice.Reason == ScreenEncoderChoice.ReasonFailures) App.Log($"Transmisja: karta zawiodła {GpuFailures} razy na tym komputerze w wersji {Updater.Version} — koduje procesor");
            if (choice.Reason == ScreenEncoderChoice.ReasonRemote) App.Log("Transmisja: administrator chwilowo wyłączył kodowanie kartą (wyłącznik gpuEncode) — koduje procesor");
            if (choice.Gpu) CrashWatch.Stream(null, true, "karta (start)"); // 6.10.2: awaria przy tworzeniu kodera karty też trafi do raportu
            var why = choice.Gpu ? await StartGpu(w, h, fps, withAudio) : choice.Reason;
            if (_sink is null)
            {
                _push = await _c.Voice.StartScreenShare(w, h, fps, withAudio);
                if (_push is null) { _item = null; CrashWatch.Stream(null, false); return "Najpierw wejdź na kanał głosowy."; }
                Encoder = new StreamEncoderInfo("procesor", null, null, null, why, null, Encrypted: _c.Voice.Encrypted);
                App.Log($"Transmisja: koder — procesor ({why})");
            }
            CrashWatch.Stream(Encoder, true);
            if (withAudio && _c.Voice.ScreenAudio)
            {
                _audio = new ScreenAudio(_c);
                if (_audio.Start() is { } aerr) { _audio = null; App.Window?.CurrentShell?.Info(aerr + " Transmisja idzie bez dźwięku.", true); }
            }
            _c.SetStreaming(true);
            IDirect3DDevice capDev;
            if (_gdev is { } gd) capDev = gd.WinRt;
            else capDev = _dev = Direct3D.Create();
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(capDev, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            _pool.FrameArrived += OnFrame;
            _session = _pool.CreateCaptureSession(item);
            try { _session.IsCursorCaptureEnabled = true; } catch { }
            StartedAt = Environment.TickCount64;
            item.Closed += (_, _) => App.Window?.UiRun(() => { if (ReferenceEquals(_item, item)) Stop(); }); // tylko to okno, nie wcześniejsze
            _session.StartCapture();
            if (_sink is not null) StartWatchdog();
            App.Log($"Transmisja: {item.Size.Width}×{item.Size.Height}"); // bez tytułu okna (może zawierać nazwę dokumentu)
            return null;
        }
        catch (Exception ex)
        {
            App.Log("Transmisja: " + ex);
            Stop(silent: true);
            return "Nie udało się udostępnić ekranu: " + ex.Message;
        }
    }

    // ───────────────────────── 6.10: karta graficzna ─────────────────────────

    /// <summary>Koder karty + publikacja gotowego H.264. Zwraca powód drogi procesorem (null = koduje karta).</summary>
    async Task<string?> StartGpu(int w, int h, int fps, bool withAudio)
    {
        var rate = new EncoderRate(VoiceEngine.ScreenBitrate(w, h, fps), fps);
        GpuDevice? dev = null; GpuEncoder? enc = null;
        try
        {
            (dev, enc) = await Task.Run(() =>
            {
                var d = GpuDevice.Create(allowWarp: TestSoftware);
                try { return (d, GpuEncoder.Create(d, w, h, fps, rate.Bitrate, TestSoftware, App.Log)); }
                catch { d.Dispose(); throw; }
            });
        }
        catch (GpuUnavailableException ex)
        {
            App.Log("Transmisja (karta): nie ma czym kodować — " + ex.Message);
            return ScreenEncoderChoice.ReasonNoEncoder;
        }
        catch (Exception ex)
        {
            App.Log("Transmisja (karta): nie ruszyła — " + ex.Message);
            RecordFailure(ScreenEncoderChoice.ReasonInitFailed + ": " + ex.Message);
            Notice();
            return ScreenEncoderChoice.ReasonInitFailed;
        }
        if (enc is null) { dev.Dispose(); return ScreenEncoderChoice.ReasonNoEncoder; }
        EncodedScreen? sink = null;
        try { sink = await _c.Voice.StartEncodedScreenShare(w, h, fps, withAudio); }
        catch (Exception ex) { App.Log("Transmisja (karta): publikacja — " + ex.Message); }
        if (sink is null) { SafeDispose(enc, dev); return ScreenEncoderChoice.ReasonInitFailed; }
        if (TestNotSending) sink.SimulateWrongCodec = true;
        _gdev = dev; _rate = rate; _wd = new EncoderWatchdog();
        lock (_ps) { _ps.Clear(); if (enc.SequenceHeader is { } sh) H264AnnexB.Prepare(sh, _ps, out _); }
        enc.Output += OnEncoded;
        _genc = enc; _sink = sink;
        _fbAt = 0; _glast = 0; _healthAt = Environment.TickCount64; _reinitNow = false; _bitrateWarned = false; _healthRepublishes = 0; _lastRepublished = 0;
        Encoder = new StreamEncoderInfo("karta", "MF: " + enc.Name, enc.Hardware, enc.Vendor, null, dev.Adapter, Encrypted: _c.Voice.Encrypted, Driver: dev.Driver);
        App.Log($"Transmisja: koder — karta graficzna „{enc.Name}” ({(enc.Vendor is { Length: > 0 } v ? v : "producent nieznany")}, {(enc.Async ? "asynchroniczny" : "synchroniczny")}, " +
            $"{(enc.D3DInput ? "tekstury" : "przez pamięć")}, {enc.Conversion}) na „{dev.Adapter}”{(dev.Warp ? " (WARP)" : "")}, {w}×{h} {fps} kl/s, start {rate.Bitrate / 1000} kb/s");
        return null;
    }

    void StartWatchdog()
    {
        _wdTimer?.Dispose();
        _wdTimer = new Timer(_ => Tick(), null, 100, 100);
    }

    /// <summary>
    /// Co 100 ms (wątek zegara): strażnik kodera; przy nieruchomym ekranie podpowiedzi LiveKit (klatka kluczowa dla nowego widza od razu)
    /// i raz na sekundę powtórka ostatniego obrazu; co 1 s sprawdzenie, czy LiveKit naprawdę wysyła obraz (6.10.1).
    /// </summary>
    void Tick()
    {
        try
        {
            if (_sink is null || _toCpu || _wd is not { } wd || _genc is not { } enc) return;
            var now = Environment.TickCount64;
            if (wd.Check(now) is { } why) { ToCpu(why, failure: true); return; }
            if (now - _glast >= 100 && Interlocked.CompareExchange(ref _gbusy, 1, 0) == 0)
            {
                try
                {
                    var key = Pump(now);
                    if (key || now - _glast >= 1000)
                    {
                        var t0 = Environment.TickCount64;
                        wd.Input(t0);
                        wd.Busy(true, t0);
                        try { if (enc.Repeat(GpuEncoder.Now100ns(), false)) _glast = now; }
                        finally { wd.Busy(false, Environment.TickCount64); }
                    }
                }
                catch (Exception ex) { App.Log("Transmisja (karta, powtórka): " + ex.Message); ToCpu(ScreenEncoderChoice.ReasonCrashed + ": " + ex.Message, failure: true); }
                finally { Interlocked.Exchange(ref _gbusy, 0); }
            }
            if (now - _healthAt >= 1000 && Interlocked.CompareExchange(ref _healthBusy, 1, 0) == 0) { _healthAt = now; _ = Health(); }
        }
        catch (Exception ex) { App.Log("Transmisja (strażnik): " + ex.Message); }
    }

    /// <summary>Podpowiedzi LiveKit (co ≥ 100 ms): przepływność i klatka kluczowa. True = właśnie wymuszona klatka kluczowa.</summary>
    bool Pump(long now)
    {
        if (now - _fbAt < 100 || _sink is not { } sink || _rate is not { } rate || _genc is not { } enc || _wd is not { } wd) return false;
        _fbAt = now;
        var fb = sink.TakeFeedback();
        (bool Key, uint? Bitrate) d;
        lock (rate) d = rate.OnFeedback(fb.Key, fb.Bps, fb.Fps, now);
        if (d.Bitrate is { } br && !enc.SetBitrate(br) && !_bitrateWarned) { _bitrateWarned = true; App.Log("Transmisja (karta): koder nie zmienia przepływności w trakcie"); }
        if (!d.Key) return false;
        enc.ForceKeyframe(); wd.KeyForced();
        return true;
    }

    /// <summary>
    /// 6.10.1: LiveKit przyjmuje ramki, ale ich nie wysyła (np. ścieżka dostała inny kodek niż H.264 — raz w CI: widzowie bez obrazu,
    /// a nadawca i strażnik nic nie widzieli). Najpierw publikacja ścieżki od nowa (nowa negocjacja), za drugim razem procesor.
    /// </summary>
    async Task Health()
    {
        try
        {
            var why = await _c.Voice.CheckEncodedScreen();
            if (why is null || _sink is null || _toCpu) return;
            var diag = await _c.Voice.ScreenSendDiag();
            App.Log($"Transmisja (karta): LiveKit nie wysyła obrazu ({why}; {diag})");
            if (_healthRepublishes >= 1) { ToCpu(ScreenEncoderChoice.ReasonNotSending + ": " + why, failure: true); return; }
            _healthRepublishes++;
            if (!await _c.Voice.RepublishEncodedScreen()) { if (_sink is not null) ToCpu(ScreenEncoderChoice.ReasonNotSending + ": publikacja od nowa nie wyszła", failure: true); return; }
            try { _genc?.ForceKeyframe(); _wd?.KeyForced(); } catch { }
            App.Log("Transmisja (karta): ścieżka obrazu opublikowana od nowa");
        }
        catch (Exception ex) { App.Log("Transmisja (karta, sprawdzenie wysyłania): " + ex.Message); }
        finally { Interlocked.Exchange(ref _healthBusy, 0); }
    }

    /// <summary>
    /// 6.10.1: ile razy w tej transmisji ścieżkę gotowego H.264 trzeba było opublikować od nowa — tuż po publikacji (zły kodek) albo
    /// po sprawdzeniu wysyłania (raport „odnowieniaNadawcy”). Zostaje po przejściu na procesor, do końcowego raportu.
    /// </summary>
    public int Republishes => _sink?.Republished ?? _lastRepublished;
    int _lastRepublished, _healthRepublishes;
    long _healthAt;
    int _healthBusy;

    static void SafeDispose(GpuEncoder? enc, GpuDevice? dev) => _ = Task.Run(() =>
    {
        try { enc?.Dispose(); } catch (Exception ex) { App.Log("Transmisja (karta, zamykanie): " + ex.Message); }
        try { dev?.Dispose(); } catch (Exception ex) { App.Log("Transmisja (karta, urządzenie): " + ex.Message); }
    });

    /// <summary>Raz na uruchomienie: karta jest, ale nie ruszyła — krótka informacja (transmisja i tak idzie, procesorem).</summary>
    static void Notice()
    {
        if (_noticeShown || Options.Demo) return;
        _noticeShown = true;
        App.Window?.UiRun(() => App.Window?.CurrentShell?.Info("Karta graficzna nie mogła kodować transmisji — idzie przez procesor.", false));
    }

    /// <summary>Awaria karty na tym komputerze — po dwóch w tej wersji aplikacji procesor do następnej wersji.</summary>
    static void RecordFailure(string why)
    {
        var p = App.Prefs;
        (p.StreamGpuFailures, p.StreamGpuFailVersion) = GpuFailMemory.Record(p.StreamGpuFailures, p.StreamGpuFailVersion, Updater.Version);
        p.StreamGpuFailReason = why.Length > 120 ? why[..120] : why;
        if (!Options.Demo) p.Save();
        App.Log($"Transmisja (karta): awaria nr {p.StreamGpuFailures} na tym komputerze w wersji {Updater.Version} — {why}" +
            (p.StreamGpuFailures >= ScreenEncoderChoice.MaxFailures ? " — do następnej wersji transmisja koduje procesorem" : ""));
    }

    /// <summary>Gotowa ramka z kodera karty (wątek kodera albo przechwytywania).</summary>
    void OnEncoded(GpuEncoder enc, byte[] au, long time100ns)
    {
        try
        {
            var sink = _sink;
            if (sink is null || !ReferenceEquals(enc, _genc)) return; // stary koder po zmianie rozmiaru / przejściu na procesor
            _wd?.Output(au, Environment.TickCount64);
            byte[]? data; bool key; int clear;
            lock (_ps) data = H264AnnexB.Prepare(au, _ps, out key, out clear);
            if (data is null) return;
            // szyfrowanie LiveKit liczy jawny początek ramki w 8 bitach — dłuższy nagłówek = ramki nie do odszyfrowania u widzów
            if (clear > 255 && _c.Voice.Encrypted) { ToCpu(ScreenEncoderChoice.ReasonLongHeader + $": {clear} B", failure: true); return; }
            if (key && _rate is { } r) lock (r) r.KeyProduced(Environment.TickCount64);
            sink.Push(data, enc.Width, enc.Height, key, time100ns / 10);
        }
        catch (Exception ex) { App.Log("Transmisja (karta, ramka): " + ex.Message); }
    }

    async Task OnGpuFrame(Direct3D11CaptureFramePool pool, Direct3D11CaptureFrame frame)
    {
        if (_toCpu) return;
        var now = Environment.TickCount64;
        if (now - _glast < _frameMs || Interlocked.Exchange(ref _gbusy, 1) == 1) return;
        _glast = now;
        var enc = _genc; var sink = _sink; var rate = _rate; var dev = _gdev; var wd = _wd;
        try
        {
            if (enc is null || sink is null || rate is null || dev is null || wd is null) return;
            if (frame.ContentSize.Width != _size.Width || frame.ContentSize.Height != _size.Height)
            {
                _size = frame.ContentSize; // okno zmieniło rozmiar — nowy koder, gdy rozmiar się ustali
                if (_size.Width >= 16 && _size.Height >= 16) pool.Recreate(dev.WinRt, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
                _resizeAt = now;
                return;
            }
            if (_size.Width < 16 || _size.Height < 16) return; // zminimalizowane okno
            if (enc.Failure is { } f) throw f;
            var (tw, th) = Fit(_size.Width, _size.Height, _quality);
            if ((tw != enc.Width || th != enc.Height || enc.Fps != Fps) && (_reinitNow || now - _resizeAt > 700))
            {
                _reinitNow = false;
                enc = Reinit(dev, enc, rate, wd, tw, th);
            }
            Pump(now);
            bool admit;
            lock (rate) admit = rate.Admit(now);
            if (!admit) return;
            // podgląd dla innych co 10 s (jedno odczytanie tekstury); w szyfrowanej rozmowie bez podglądu
            if (now - _lastPreview > 10_000 && !_c.Voice.Encrypted && !_c.CallEncrypted(_c.VoiceChannelId) && !Options.Demo)
            {
                _lastPreview = now;
                var sb = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Premultiplied);
                _ = SendPreview(sb);
            }
            var t0 = Environment.TickCount64;
            wd.Input(t0); // przed podaniem — koder programowy oddaje ramkę od razu
            wd.Busy(true, t0);
            try { enc.Encode(frame.Surface, frame.ContentSize.Width, frame.ContentSize.Height, frame.SystemRelativeTime.Ticks, false); }
            finally { wd.Busy(false, Environment.TickCount64); }
        }
        catch (Exception ex)
        {
            App.Log("Transmisja (karta, klatka): " + ex.Message);
            ToCpu(ScreenEncoderChoice.ReasonCrashed + ": " + ex.Message, failure: true);
        }
        finally { Interlocked.Exchange(ref _gbusy, 0); }
    }

    /// <summary>Nowy koder w nowym rozmiarze / klatkach (zmiana okna, czujnik cięcia) — to samo urządzenie, ta sama publikacja.</summary>
    GpuEncoder Reinit(GpuDevice dev, GpuEncoder old, EncoderRate rate, EncoderWatchdog wd, int w, int h)
    {
        uint br;
        lock (rate) { rate.SetLimits(VoiceEngine.ScreenBitrate(w, h, Fps), Fps); br = rate.Bitrate; }
        var ne = GpuEncoder.Create(dev, w, h, Fps, br, TestSoftware, App.Log) ?? throw new GpuEncoderException("koder zniknął przy zmianie rozmiaru");
        ne.Output += OnEncoded;
        _genc = ne;
        old.Output -= OnEncoded;
        lock (_ps) { _ps.Clear(); if (ne.SequenceHeader is { } sh) H264AnnexB.Prepare(sh, _ps, out _); }
        wd.Restart();
        SafeDispose(old, null);
        _c.Voice.ScreenHeight = h;
        App.Log($"Transmisja (karta): nowy koder {w}×{h} {Fps} kl/s");
        return ne;
    }

    /// <summary>
    /// Karta przestała kodować (wyjątek, strażnik, za długi nagłówek w rozmowie szyfrowanej) — ta sama transmisja dalej procesorem,
    /// bez ponownego wybierania okna. Po awarii: 720p i najwyżej 30 kl/s (procesor bywa słaby) i krótka informacja.
    /// </summary>
    void ToCpu(string why, bool failure)
    {
        if (Interlocked.CompareExchange(ref _switching, 1, 0) != 0) return; // przechwytywanie i strażnik mogą zauważyć to samo naraz
        App.Log($"Transmisja: przejście z karty na procesor — {why}");
        if (failure) RecordFailure(why);
        var w = App.Window;
        if (w is null) { Volatile.Write(ref _switching, 0); return; }
        w.UiRun(() => _ = ToCpuNow(why, failure));
    }

    async Task ToCpuNow(string why, bool failure)
    {
        try
        {
            var item = _item;
            if (item is null || _sink is null) return; // w międzyczasie zatrzymana
            var before = Encoder;
            var enc = _genc; var dev = _gdev;
            _wdTimer?.Dispose(); _wdTimer = null;
            _lastRepublished = _sink?.Republished ?? _lastRepublished;
            _sink = null; _genc = null; _rate = null; _wd = null; _gdev = null;
            if (enc is not null) enc.Output -= OnEncoded;
            // przechwytywanie od nowa na zwykłym urządzeniu (karta mogła zniknąć — reset sterownika)
            try { _session?.Dispose(); } catch { }
            try { if (_pool is not null) { _pool.FrameArrived -= OnFrame; _pool.Dispose(); } } catch { }
            _session = null; _pool = null;
            SafeDispose(enc, dev);
            if (failure) { _quality = "720p"; _frameMs = Math.Max(_frameMs, 33); }
            _size = item.Size;
            var (tw, th) = Fit(_size.Width, _size.Height, _quality);
            _tw = tw; _th = th;
            Interlocked.Exchange(ref _busy, 0);
            var push = await _c.Voice.ScreenToCpu(tw, th, Fps);
            if (!ReferenceEquals(_item, item)) { _ = _c.Voice.StopScreenShare(); return; } // w międzyczasie zatrzymana
            _push = push;
            if (_push is null) { App.Log("Transmisja: przejście na procesor — rozmowa się skończyła"); Stop(); return; }
            Encoder = (before ?? new StreamEncoderInfo("karta", null, null, null, null, null)) with { Path = "procesor", Reason = why, Fallback = true };
            _dev = Direct3D.Create();
            _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_dev, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            _pool.FrameArrived += OnFrame;
            _session = _pool.CreateCaptureSession(item);
            try { _session.IsCursorCaptureEnabled = true; } catch { }
            _session.StartCapture();
            _c.Voice.ScreenHeight = th;
            App.Log($"Transmisja: dalej procesorem ({why}), {tw}×{th} {Fps} kl/s");
            CrashWatch.Stream(Encoder, true);
            if (before is not null) { try { EncoderFellBack?.Invoke(before, Encoder); } catch { } }
            if (failure && !Options.Demo) App.Window?.CurrentShell?.Info($"Karta graficzna przestała kodować transmisję — dalej idzie przez procesor ({_quality}, {Fps} kl/s).", false);
        }
        catch (Exception ex) { App.Log("Transmisja: przejście na procesor — " + ex); try { Stop(); } catch { } }
        finally { Volatile.Write(ref _switching, 0); }
    }

    /// <summary>Próba w CI: ile ramek oddał koder karty.</summary>
    internal long GpuOutputs => _genc?.Outputs ?? 0;

    /// <summary>Do dziennika (próba w CI): stan kodera karty, strażnika i podpowiedzi LiveKit.</summary>
    internal string GpuStats()
    {
        var e = _genc; var r = _rate; var w = _wd; var k = _sink;
        if (e is null) return $"koder: {Encoder?.Path ?? "-"}";
        return $"koder karty: {e.Name}, ramki {e.Frames}→{e.Outputs}, strażnik: we {w?.Inputs} wy {w?.Outputs} IDR {w?.Keys}, " +
            $"prośby o IDR {r?.KeyRequests}/{r?.KeysForced}, przepływność {r?.Bitrate / 1000} kb/s (cel LiveKit {r?.LastTargetBps / 1000}), LiveKit przyjął {k?.Accepted}, odrzucił {k?.Dropped}";
    }

    // ───────────────────────── droga procesorem (jak przed 6.10) ─────────────────────────

    /// <summary>Rozmiar wysyłanego obrazu: mieści się w wybranej jakości (720p / 1080p / 1440p), z zachowaniem proporcji.</summary>
    static (int W, int H) Fit(int w, int h, string quality)
    {
        w = Math.Max(2, w); h = Math.Max(2, h);
        var (mw, mh) = quality switch { "720p" => (1280, 720), "1440p" => (2560, 1440), _ => (1920, 1080) };
        // pionowy ekran / okno: ograniczamy dłuższy bok tak samo
        if (h > w) (mw, mh) = (mh, mw);
        var k = Math.Min(1.0, Math.Min(mw / (double)w, mh / (double)h));
        return ((int)(w * k) & ~1, (int)(h * k) & ~1);
    }

    /// <summary>Zmniejszenie klatki BGRA (średnia z 4 sąsiednich pikseli — tekst zostaje czytelny). Wiersze liczone równolegle.</summary>
    static unsafe void Scale(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
    {
        var fx = (sw << 16) / dw;
        var fy = (sh << 16) / dh;
        fixed (byte* ps = src, pd = dst)
        {
            var s0 = (IntPtr)ps; var d0 = (IntPtr)pd;
            Parallel.For(0, dh, y =>
            {
                var sp = (byte*)s0; var dp = (byte*)d0;
                var sy = Math.Min(sh - 2, (y * fy) >> 16);
                var r0 = sp + (long)sy * sw * 4;
                var r1 = r0 + sw * 4;
                var o = dp + (long)y * dw * 4;
                for (var x = 0; x < dw; x++)
                {
                    var sx = Math.Min(sw - 2, (x * fx) >> 16) * 4;
                    o[0] = (byte)((r0[sx] + r0[sx + 4] + r1[sx] + r1[sx + 4] + 2) >> 2);
                    o[1] = (byte)((r0[sx + 1] + r0[sx + 5] + r1[sx + 1] + r1[sx + 5] + 2) >> 2);
                    o[2] = (byte)((r0[sx + 2] + r0[sx + 6] + r1[sx + 2] + r1[sx + 6] + 2) >> 2);
                    o[3] = 255;
                    o += 4;
                }
            });
        }
    }

    async void OnFrame(Direct3D11CaptureFramePool pool, object _)
    {
        using var frame = pool.TryGetNextFrame();
        if (frame is null) return;
        // 6.10: koduje karta (albo właśnie przechodzimy na procesor)
        if (_sink is not null || _toCpu)
        {
            try { await OnGpuFrame(pool, frame); } catch (Exception ex) { App.Log("Transmisja (karta): " + ex.Message); }
            return;
        }
        if (_push is null) return;
        var now = Environment.TickCount64;
        if (now - _last < _frameMs || Interlocked.Exchange(ref _busy, 1) == 1) return;
        _last = now;
        try
        {
            if (frame.ContentSize.Width != _size.Width || frame.ContentSize.Height != _size.Height)
            {
                _size = frame.ContentSize; // okno zmieniło rozmiar
                pool.Recreate(_dev, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _size);
                return;
            }
            using var sb = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Premultiplied);
            // 6.8: w szyfrowanej rozmowie (prywatnej i na kanale) bez podglądu na serwerze — kadr szedłby do serwera bez szyfrowania (serwer i tak odrzuca: 409)
            if (now - _lastPreview > 10_000 && !_c.Voice.Encrypted && !_c.CallEncrypted(_c.VoiceChannelId) && !Options.Demo) { _lastPreview = now; _ = SendPreview(SoftwareBitmap.Copy(sb)); }
            var w = sb.PixelWidth & ~1; var h = sb.PixelHeight & ~1;
            var full = sb.PixelWidth * sb.PixelHeight * 4;
            if (_buf.Length != full) _buf = new byte[full];
            sb.CopyToBuffer(_buf.AsBuffer());
            // większe niż wybrana jakość → zmniejszamy (okno mogło też zmienić rozmiar)
            var (tw, th) = Fit(sb.PixelWidth, sb.PixelHeight, _quality);
            if (tw < w || th < h)
            {
                if (_scaled.Length != tw * th * 4) _scaled = new byte[tw * th * 4];
                Scale(_buf, sb.PixelWidth, sb.PixelHeight, _scaled, tw, th);
                _push(_scaled, tw, th);
            }
            else if (w != sb.PixelWidth || h != sb.PixelHeight)
            {
                // nieparzyste wymiary: przycinamy do parzystych (wymóg kodera)
                var cropped = new byte[w * h * 4];
                for (var y = 0; y < h; y++) Buffer.BlockCopy(_buf, y * sb.PixelWidth * 4, cropped, y * w * 4, w * 4);
                _push(cropped, w, h);
            }
            else _push(_buf, w, h);
        }
        catch (Exception ex) { App.Log("Transmisja (klatka): " + ex.Message); }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    /// <summary>Mały kadr (480 px, JPEG) dla podglądu u innych — co 10 s.</summary>
    async Task SendPreview(SoftwareBitmap sb)
    {
        try
        {
            using (sb)
            {
                using var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ms);
                enc.SetSoftwareBitmap(SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore));
                var k = Math.Min(1.0, 480.0 / Math.Max(1, sb.PixelWidth));
                enc.BitmapTransform.ScaledWidth = (uint)Math.Max(2, sb.PixelWidth * k);
                enc.BitmapTransform.ScaledHeight = (uint)Math.Max(2, sb.PixelHeight * k);
                enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
                await enc.FlushAsync();
                var bytes = new byte[ms.Size];
                ms.Seek(0);
                await ms.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, Windows.Storage.Streams.InputStreamOptions.None);
                if (bytes.Length > 100) await _c.Api.PostImage("voice/preview", new MemoryStream(bytes), "image/jpeg");
            }
        }
        catch (Exception ex) { App.Log("Podgląd transmisji: " + ex.Message); }
    }

    public void Stop(bool silent = false)
    {
        var was = _session is not null || _push is not null || _sink is not null || _toCpu;
        _wdTimer?.Dispose(); _wdTimer = null;
        try { _session?.Dispose(); } catch { }
        try { if (_pool is not null) { _pool.FrameArrived -= OnFrame; _pool.Dispose(); } } catch { }
        _session = null; _pool = null; _push = null; _item = null;
        // 6.10: koder karty i jego urządzenie — w tle (wątek kodera kończy się do 1,5 s)
        var enc = _genc; var gdev = _gdev;
        _lastRepublished = _sink?.Republished ?? _lastRepublished;
        _sink = null; _genc = null; _gdev = null; _rate = null; _wd = null;
        if (enc is not null) enc.Output -= OnEncoded;
        if (enc is not null || gdev is not null) SafeDispose(enc, gdev);
        try { _audio?.Stop(); } catch { }
        _audio = null;
        try { (_dev as IDisposable)?.Dispose(); } catch { }
        _dev = null;
        CrashWatch.Stream(Encoder, false); // 6.10.2: znacznik uruchomienia — bez transmisji (także gdy start się nie udał)
        if (!was) return;
        _ = _c.Voice.StopScreenShare();
        _c.SetStreaming(false);
        if (!silent) Stopped?.Invoke();
    }

    public void Dispose() => Stop(silent: true);
}
