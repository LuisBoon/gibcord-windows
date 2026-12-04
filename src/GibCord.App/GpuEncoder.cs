using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D10;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Variant;
using Windows.Win32.System.WinRT.Direct3D11;

namespace GibCord.App;

// ───────────────────────── 6.10: transmisja ekranu kodowana kartą graficzną ─────────────────────────
// Windows.Graphics.Capture (tekstura BGRA na karcie) → procesor wideo karty (ID3D11VideoProcessor: BGRA → NV12 i zmniejszenie)
// → sprzętowy koder H.264 Media Foundation (AMD / NVIDIA / Intel; asynchroniczny, niskie opóźnienie, CBR, bez klatek B)
// → gotowe H.264 do LiveKit (EncodedScreen). Obraz nie wraca do pamięci procesora. Interop: CsWin32 (NativeMethods.txt).
// Każdy błąd = wyjątek albo Failure → ScreenShare przechodzi na dzisiejszą drogę procesorem.

/// <summary>Błąd kodera karty — opis po polsku do dziennika (i HRESULT).</summary>
class GpuEncoderException(string message, int hr = 0) : Exception(hr == 0 ? message : $"{message} (0x{hr:X8})")
{
    public int Hr { get; } = hr;
}

/// <summary>Na tym komputerze nie ma czym kodować kartą (brak Direct3D 11 z wideo, maszyna wirtualna, pulpit zdalny) — to nie awaria.</summary>
sealed class GpuUnavailableException(string message, int hr = 0) : GpuEncoderException(message, hr);

/// <summary>Kody Media Foundation (HRESULT), których nie ma w metadanych CsWin32 jako stałych.</summary>
static class Mf
{
    public static readonly HRESULT S_OK = (HRESULT)0;
    public static readonly HRESULT E_NOTIMPL = (HRESULT)unchecked((int)0x80004001);
    public static readonly HRESULT NeedMoreInput = (HRESULT)unchecked((int)0xC00D6D72);   // MF_E_TRANSFORM_NEED_MORE_INPUT
    public static readonly HRESULT StreamChange = (HRESULT)unchecked((int)0xC00D6D61);    // MF_E_TRANSFORM_STREAM_CHANGE
    public static readonly HRESULT NotAccepting = (HRESULT)unchecked((int)0xC00D36B5);    // MF_E_NOTACCEPTING
}

static unsafe class Com
{
    public static T* QI<T>(void* obj) where T : unmanaged, IComIID
    {
        if (obj is null) return null;
        T* r = null;
        var iid = (Guid*)Unsafe.AsPointer(ref Unsafe.AsRef(in T.Guid));
        return ((IUnknown*)obj)->QueryInterface(iid, (void**)&r).Succeeded ? r : null;
    }

    public static void Release<T>(ref T* p) where T : unmanaged
    {
        var x = p; p = null;
        if (x is not null) ((IUnknown*)x)->Release();
    }

    public static void Check(HRESULT hr, string what) { if (hr.Failed) throw new GpuEncoderException(what, hr.Value); }

    public static Guid* Iid<T>() where T : unmanaged, IComIID => (Guid*)Unsafe.AsPointer(ref Unsafe.AsRef(in T.Guid));
}

/// <summary>
/// 6.10: urządzenie Direct3D 11 dla transmisji kartą — jedno dla przechwytywania (WGC), procesora wideo i kodera Media Foundation,
/// z ochroną wielowątkową (wątki przechwytywania, kodera i sterownika). Koder szukamy na TEJ karcie (LUID).
/// </summary>
sealed unsafe class GpuDevice : IDisposable
{
    public ID3D11Device* Device;
    public ID3D11DeviceContext* Context;
    public ID3D11VideoDevice* Video;
    public ID3D11VideoContext* VideoContext;
    public IMFDXGIDeviceManager* Manager;
    public LUID Luid;
    public string Adapter { get; private set; } = "";
    /// <summary>6.10.2: wersja sterownika karty (np. „31.0.15.3623”) — do raportu transmisji i raportu awarii.</summary>
    public string? Driver { get; private set; }
    public uint VendorId { get; private set; }
    public bool Warp { get; private set; }
    /// <summary>To samo urządzenie dla Windows.Graphics.Capture (pula klatek).</summary>
    public IDirect3DDevice WinRt { get; private set; } = null!;
    bool _mf;
    /// <summary>Wspólna blokada kontekstu urządzenia (procesor wideo, kopie) — koder Media Foundation ma własną (menedżer DXGI).</summary>
    public readonly object Gate = new();

    /// <param name="allowWarp">Tylko próba w CI: gdy nie ma karty, programowe WARP (bez tego — błąd, czyli procesor jak dziś).</param>
    public static GpuDevice Create(bool allowWarp)
    {
        var d = new GpuDevice();
        try { d.Init(allowWarp); return d; }
        catch { d.Dispose(); throw; }
    }

    void Init(bool allowWarp)
    {
        Com.Check(PInvoke.MFStartup(PInvoke.MF_VERSION, 1 /* MFSTARTUP_LITE */), "Media Foundation się nie uruchamia");
        _mf = true;
        var hr = Open(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE);
        // próba w CI (bez karty): „Microsoft Basic Render Driver” nie ma procesora wideo — może WARP ma; jeśli nie, konwersja procesorem
        if (allowWarp && (hr.Failed || Video is null))
        {
            var hw = Take();
            var whr = Open(D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP);
            if (whr.Succeeded && Video is not null) { Warp = true; hw.Release(); hr = whr; }
            else if (hw.Device is not null) { Take().Release(); Put(hw); hr = default; }
            else if (whr.Succeeded) { Warp = true; hr = whr; }
        }
        if (hr.Failed) throw new GpuUnavailableException("karta bez Direct3D 11 z obsługą wideo", hr.Value);
        if (Video is null || VideoContext is null)
        {
            if (!allowWarp) throw new GpuUnavailableException("karta bez procesora wideo Direct3D 11");
            Com.Release(ref Video); Com.Release(ref VideoContext);
            NoVideo = true;
        }
        var dev = Device;
        // przechwytywanie, konwersja i koder korzystają z jednego urządzenia z różnych wątków
        var mt = Com.QI<ID3D10Multithread>(dev);
        if (mt is not null) { mt->SetMultithreadProtected(true); mt->Release(); }
        var dxgi = Com.QI<IDXGIDevice>(dev);
        if (dxgi is null) throw new GpuEncoderException("brak IDXGIDevice");
        try
        {
            IDXGIAdapter* ad = null;
            dxgi->GetAdapter(&ad);
            var desc = ad->GetDesc();
            Driver = CrashWatch.DriverOf(ad);
            ad->Release();
            Luid = desc.AdapterLuid; VendorId = desc.VendorId;
            Adapter = new string(desc.Description.AsSpan()).TrimEnd('\0').Trim();
            WinRt = Direct3D.FromDxgi((IntPtr)dxgi);
        }
        finally { dxgi->Release(); }
        uint token;
        IMFDXGIDeviceManager* m = null;
        Com.Check(PInvoke.MFCreateDXGIDeviceManager(&token, &m), "menedżer DXGI Media Foundation");
        Manager = m;
        m->ResetDevice((IUnknown*)dev, token);
    }

    /// <summary>Próba w CI bez procesora wideo: koder dostaje obraz przekonwertowany procesorem (tylko z programowym koderem).</summary>
    public bool NoVideo { get; private set; }

    HRESULT Open(D3D_DRIVER_TYPE type)
    {
        var flags = D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
        ID3D11Device* dev = null; ID3D11DeviceContext* ctx = null;
        var hr = PInvoke.D3D11CreateDevice(null, type, HMODULE.Null, flags, null, 0, PInvoke.D3D11_SDK_VERSION, &dev, null, &ctx);
        if (hr.Failed) return hr;
        Device = dev; Context = ctx;
        Video = Com.QI<ID3D11VideoDevice>(dev);
        VideoContext = Com.QI<ID3D11VideoContext>(ctx);
        return hr;
    }

    struct Devs
    {
        public ID3D11Device* Device; public ID3D11DeviceContext* Context; public ID3D11VideoDevice* Video; public ID3D11VideoContext* VideoContext;
        public void Release()
        {
            if (VideoContext is not null) VideoContext->Release();
            if (Video is not null) Video->Release();
            if (Context is not null) Context->Release();
            if (Device is not null) Device->Release();
        }
    }

    Devs Take()
    {
        var x = new Devs { Device = Device, Context = Context, Video = Video, VideoContext = VideoContext };
        Device = null; Context = null; Video = null; VideoContext = null;
        return x;
    }

    void Put(Devs x) { Device = x.Device; Context = x.Context; Video = x.Video; VideoContext = x.VideoContext; }

    public void Dispose()
    {
        try { (WinRt as IDisposable)?.Dispose(); } catch { }
        Com.Release(ref Manager);
        Com.Release(ref VideoContext);
        Com.Release(ref Video);
        Com.Release(ref Context);
        Com.Release(ref Device);
        if (_mf) { _mf = false; try { PInvoke.MFShutdown(); } catch { } }
    }
}

/// <summary>
/// 6.10: koder H.264 Media Foundation na karcie graficznej + procesor wideo (BGRA → NV12 + zmniejszenie). Jeden rozmiar obrazu —
/// po zmianie rozmiaru okna albo jakości ScreenShare tworzy nowy (to samo urządzenie). Koder sprzętowy jest asynchroniczny
/// (zdarzenia „potrzebuję klatki” / „mam wynik” na osobnym wątku); programowy koder Microsoftu (tylko próba w CI) — synchroniczny.
/// </summary>
sealed unsafe class GpuEncoder : IDisposable
{
    const uint METransformNeedInput = 601, METransformHaveOutput = 602, METransformDrainComplete = 603, MEError = 1, MEUnknown = 0;
    const int Slots = 6; // tekstury NV12 po kolei (koder trzyma 1–2)

    readonly GpuDevice _d;
    readonly object _gate = new();
    IMFActivate* _act;
    IMFTransform* _mft;
    ICodecAPI* _codec;
    IMFMediaEventGenerator* _events;
    uint _inId, _outId;
    bool _providesSamples;
    uint _outSize;
    // procesor wideo
    ID3D11VideoProcessorEnumerator* _vpEnum;
    ID3D11VideoProcessor* _vp;
    int _vpSrcW, _vpSrcH;
    readonly ID3D11Texture2D*[] _nv12 = new ID3D11Texture2D*[Slots];
    readonly ID3D11VideoProcessorOutputView*[] _outViews = new ID3D11VideoProcessorOutputView*[Slots];
    ID3D11Texture2D* _staging;   // koder bez tekstur (programowy) — NV12 do pamięci
    ID3D11Texture2D* _copy;      // gdy tekstury WGC nie da się podać procesorowi wideo — najpierw kopia
    ID3D11Texture2D* _cpuStaging; // tylko próba w CI bez procesora wideo
    int _cpuW, _cpuH;
    int _copyW, _copyH;
    bool _copyMode;
    int _slot;
    // koder asynchroniczny: ile razy prosił o klatkę i klatka czekająca na prośbę
    int _needInput;
    IMFSample* _pending;
    Thread? _thread;
    volatile bool _stop;
    bool _disposed;
    long _frames, _outputs;

    public string Name { get; private set; } = "";
    public string Vendor { get; private set; } = "";
    public bool Hardware { get; private set; }
    public bool Async { get; private set; }
    /// <summary>Koder bierze tekstury z karty (inaczej obraz idzie przez pamięć — tylko koder programowy).</summary>
    public bool D3DInput { get; private set; }
    /// <summary>Czym idzie konwersja BGRA → NV12 (do dziennika).</summary>
    public string Conversion => _d.NoVideo ? "konwersja procesorem (tylko próba CI)" : _d.Warp ? "procesor wideo WARP" : "procesor wideo karty";
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public uint Bitrate { get; private set; }
    /// <summary>SPS/PPS z typu wyjściowego kodera (Annex-B), gdy koder go podaje — na wypadek IDR bez nich.</summary>
    public byte[]? SequenceHeader { get; private set; }
    /// <summary>Błąd na wątku kodera (zdarzenie MEError, reset sterownika…) — przechwytywanie sprawdza go przy każdej klatce.</summary>
    public Exception? Failure { get; private set; }
    public long Frames => Interlocked.Read(ref _frames);
    public long Outputs => Interlocked.Read(ref _outputs);
    /// <summary>Gotowa ramka H.264 (Annex-B), czas w jednostkach 100 ns. Wątek kodera (asynchroniczny) albo przechwytywania (programowy).</summary>
    public event Action<GpuEncoder, byte[], long>? Output;
    /// <summary>Próba w CI: po tylu ramkach koder „pada” (wyjątek — sprawdzenie przejścia na procesor w trakcie).</summary>
    public static int TestFailAfter;
    /// <summary>Próba w CI: po tylu ramkach koder milknie bez błędu (zawieszony sterownik) — musi to wykryć strażnik.</summary>
    public static int TestStallAfter;

    GpuEncoder(GpuDevice d, int w, int h, int fps, uint bitrate) { _d = d; Width = w; Height = h; Fps = Math.Clamp(fps, 1, 60); Bitrate = bitrate; }

    /// <summary>
    /// Koder H.264 na karcie urządzenia <paramref name="d"/>. Null = brak sprzętowego kodera H.264 (maszyna wirtualna, pulpit zdalny,
    /// Windows N bez Media Feature Pack, „Microsoft Basic Render Driver”). Wyjątek = koder jest, ale nie dał się ustawić.
    /// <paramref name="software"/>: tylko próba w CI — programowy koder H.264 Microsoftu zamiast karty.
    /// </summary>
    public static GpuEncoder? Create(GpuDevice d, int w, int h, int fps, uint bitrate, bool software, Action<string>? log = null)
    {
        var e = new GpuEncoder(d, w & ~1, h & ~1, fps, bitrate);
        try { return e.Init(software, log) ? e : Dead(e); }
        catch { e.Dispose(); throw; }
        static GpuEncoder? Dead(GpuEncoder e) { e.Dispose(); return null; }
    }

    bool Init(bool software, Action<string>? log)
    {
        var inT = new MFT_REGISTER_TYPE_INFO { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = PInvoke.MFVideoFormat_NV12 };
        var outT = new MFT_REGISTER_TYPE_INFO { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = PInvoke.MFVideoFormat_H264 };
        var flags = software
            ? MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER
            : MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG.MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER;
        IMFActivate** arr = null; uint n = 0;
        // koder na tej samej karcie co przechwytywanie (laptopy z dwiema kartami) — MFTEnum2 z LUID (Windows 10 1703+)
        IMFAttributes* attrs = null;
        var hr = PInvoke.MFCreateAttributes(&attrs, 1);
        if (hr.Succeeded && !software)
        {
            var luid = _d.Luid;
            var key = PInvoke.MFT_ENUM_ADAPTER_LUID;
            try { attrs->SetBlob(&key, (byte*)&luid, (uint)sizeof(LUID)); } catch { }
        }
        var cat = PInvoke.MFT_CATEGORY_VIDEO_ENCODER;
        try { hr = PInvoke.MFTEnum2(cat, flags, &inT, &outT, software ? null : attrs, &arr, &n); }
        catch (EntryPointNotFoundException) { hr = Mf.E_NOTIMPL; }
        if (hr.Failed) { arr = null; n = 0; hr = PInvoke.MFTEnumEx(cat, flags, &inT, &outT, &arr, &n); }
        Com.Release(ref attrs);
        if (hr.Failed || n == 0 || arr is null)
        {
            if (arr is not null) PInvoke.CoTaskMemFree(arr);
            log?.Invoke($"Transmisja (karta): brak {(software ? "programowego" : "sprzętowego")} kodera H.264 na „{_d.Adapter}”" + (hr.Failed ? $" (0x{hr.Value:X8})" : ""));
            return false;
        }
        Exception? last = null;
        try
        {
            for (var i = 0; i < n && _mft is null; i++)
            {
                var a = arr[i];
                var name = Str(a, PInvoke.MFT_FRIENDLY_NAME_Attribute) ?? "koder H.264";
                var ven = Str(a, PInvoke.MFT_ENUM_HARDWARE_VENDOR_ID_Attribute);
                IMFTransform* t = null;
                try
                {
                    t = (IMFTransform*)a->ActivateObject(Com.Iid<IMFTransform>());
                    _mft = t;
                    Name = name; Vendor = GibCord.Core.Voice.ScreenEncoderChoice.Vendor(ven); Hardware = !software;
                    Configure();
                    _act = a; a->AddRef();
                }
                catch (Exception ex)
                {
                    last = new GpuEncoderException($"{name}: {_step} — {ex.Message}", ex.HResult);
                    log?.Invoke($"Transmisja (karta): {name} nie ruszył — krok „{_step}”: {ex.Message} (0x{ex.HResult:X8}, asynchroniczny {Async}, tekstury {D3DInput})");
                    Teardown(final: false);
                    try { a->ShutdownObject(); } catch { }
                }
            }
        }
        finally
        {
            for (var i = 0; i < n; i++) arr[i]->Release();
            PInvoke.CoTaskMemFree(arr);
        }
        if (_mft is null) throw last ?? new GpuEncoderException("żaden koder H.264 nie ruszył");
        BuildTextures();
        return true;
    }

    static string? Str(IMFActivate* a, Guid key)
    {
        PWSTR s = default; uint len = 0;
        if (a->GetAllocatedString(&key, &s, &len).Failed || s.Value is null) return null;
        try { return new string(s.Value, 0, (int)len); }
        finally { PInvoke.CoTaskMemFree(s.Value); }
    }

    static bool U32(IMFAttributes* a, Guid key, out uint v)
    {
        uint x = 0;
        var ok = a->GetUINT32(&key, &x).Succeeded;
        v = x;
        return ok;
    }

    /// <summary>Który krok ustawiania kodera trwa — w komunikacie błędu (dziennik, raport), żeby było wiadomo, co odrzucił sterownik.</summary>
    string _step = "";

    void Configure()
    {
        // atrybuty: asynchroniczny (sprzęt) — odblokowanie; Direct3D 11 — menedżer urządzenia; niskie opóźnienie
        _step = "atrybuty";
        IMFAttributes* at = null;
        try { _mft->GetAttributes(&at); } catch { at = null; }
        if (at is not null)
        {
            try
            {
                Async = U32(at, PInvoke.MF_TRANSFORM_ASYNC, out var asy) && asy != 0;
                if (Async) { var k = PInvoke.MF_TRANSFORM_ASYNC_UNLOCK; at->SetUINT32(&k, 1); }
                D3DInput = U32(at, PInvoke.MF_SA_D3D11_AWARE, out var aw) && aw != 0;
                try { var k = PInvoke.MF_LOW_LATENCY; at->SetUINT32(&k, 1); } catch { }
            }
            finally { at->Release(); }
        }
        if (!Hardware) D3DInput = false; // koder programowy (tylko próba CI) — obraz przez pamięć, bez menedżera Direct3D
        if (D3DInput)
        {
            _step = "menedżer Direct3D";
            try { _mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_d.Manager); }
            catch (Exception ex)
            {
                // koder sprzętowy bez tekstur z karty (np. AMD) nie zadziała — programowy weźmie obraz przez pamięć
                if (Hardware) throw new GpuEncoderException("koder nie przyjął urządzenia Direct3D: " + ex.Message, ex.HResult);
                D3DInput = false;
            }
        }
        uint inId = 0, outId = 0;
        try { _mft->GetStreamIDs(1, &inId, 1, &outId); } catch { inId = 0; outId = 0; } // E_NOTIMPL = strumienie 0 i 0
        _inId = inId; _outId = outId;
        _codec = Com.QI<ICodecAPI>(_mft);
        // część koderów (NVIDIA, programowy Microsoftu) chce trybu i klatek B przed typem wyjściowym — ustawiamy przed i po
        _step = "tryby kodera"; CodecModes(before: true);
        _step = "typ wyjścia H.264"; SetOutputType();
        _step = "typ wejścia NV12"; SetInputType();
        _step = "tryby kodera po typach"; CodecModes(before: false);
        _step = "informacje o strumieniu";
        MFT_OUTPUT_STREAM_INFO oi = default;
        _mft->GetOutputStreamInfo(_outId, &oi);
        _providesSamples = (oi.dwFlags & 0x100 /* PROVIDES_SAMPLES */) != 0 || (oi.dwFlags & 0x200 /* CAN_PROVIDE_SAMPLES */) != 0;
        _outSize = Math.Max(oi.cbSize, (uint)(Width * Height * 3 / 2));
        ReadSequenceHeader();
        // start strumienia: koder asynchroniczny bez START_OF_STREAM nie poprosi o klatki; dla synchronicznego te komunikaty są opcjonalne
        foreach (var (msg, name) in new[] { (MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, "opróżnienie"), (MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, "początek strumienia"), (MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, "start strumienia") })
        {
            _step = name;
            try { _mft->ProcessMessage(msg, 0); }
            catch when (!Async || msg == MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH) { }
        }
        _step = "zdarzenia";
        if (Async)
        {
            _events = Com.QI<IMFMediaEventGenerator>(_mft);
            if (_events is null) throw new GpuEncoderException("koder asynchroniczny bez zdarzeń");
            _thread = new Thread(EventLoop) { IsBackground = true, Name = "Koder karty", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }
    }

    void CodecModes(bool before)
    {
        if (_codec is null) { if (!before && Hardware) throw new GpuEncoderException("koder bez ICodecAPI (przepływność)"); return; }
        Set(typeof(CODECAPI_AVLowLatencyMode).GUID, Bool(true), "niskie opóźnienie");
        Set(typeof(CODECAPI_AVEncCommonRateControlMode).GUID, U4((uint)eAVEncCommonRateControlMode.eAVEncCommonRateControlMode_CBR), "CBR");
        Set(typeof(CODECAPI_AVEncCommonMeanBitRate).GUID, U4(Bitrate), "przepływność");
        Set(typeof(CODECAPI_AVEncMPVDefaultBPictureCount).GUID, U4(0), "bez klatek B");
        // klatki kluczowe na prośbę widzów; co 30 s zapasowa (gdyby prośba zginęła)
        Set(typeof(CODECAPI_AVEncMPVGOPSize).GUID, U4((uint)(Fps * 30)), "GOP");
    }

    bool Set(Guid api, VARIANT v, string what)
    {
        if (_codec is null) return false;
        var hr = _codec->SetValue(&api, &v);
        return hr.Succeeded;
    }

    static VARIANT U4(uint x) { VARIANT v = default; v.vt = VARENUM.VT_UI4; v.Anonymous.Anonymous.Anonymous.ulVal = x; return v; }
    static VARIANT Bool(bool x) { VARIANT v = default; v.vt = VARENUM.VT_BOOL; v.boolVal = x ? VARIANT_BOOL.VARIANT_TRUE : VARIANT_BOOL.VARIANT_FALSE; return v; }

    static ulong Pack(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

    void SetOutputType()
    {
        Exception? last = null;
        // Baseline (66), potem Constrained Baseline (256) — LiveKit negocjuje 42e01f, strumień Baseline bez FMO/ASO dekoduje się tak samo
        foreach (var profile in new[] { (uint)eAVEncH264VProfile.eAVEncH264VProfile_Base, (uint)eAVEncH264VProfile.eAVEncH264VProfile_ConstrainedBase })
        {
            IMFMediaType* t = null;
            Com.Check(PInvoke.MFCreateMediaType(&t), "MFCreateMediaType");
            try
            {
                SetGuid(t, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
                SetGuid(t, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);
                Set32(t, PInvoke.MF_MT_AVG_BITRATE, Bitrate);
                Set64(t, PInvoke.MF_MT_FRAME_SIZE, Pack(Width, Height));
                Set64(t, PInvoke.MF_MT_FRAME_RATE, Pack(Fps, 1));
                Set64(t, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
                Set32(t, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
                Set32(t, PInvoke.MF_MT_MPEG2_PROFILE, profile);
                _mft->SetOutputType(_outId, t, 0);
                return;
            }
            catch (Exception ex) { last = ex; }
            finally { t->Release(); }
        }
        throw new GpuEncoderException("koder nie przyjął H.264 Baseline: " + last?.Message, last?.HResult ?? 0);
    }

    void SetInputType()
    {
        // najpierw typ zaproponowany przez koder (NV12), uzupełniony o rozmiar i klatki; inaczej własny
        for (uint i = 0; i < 32; i++)
        {
            IMFMediaType* t = null;
            var hr = _mft->GetInputAvailableType(_inId, i, &t);
            if (hr.Failed || t is null) break;
            try
            {
                Guid sub; var k = PInvoke.MF_MT_SUBTYPE;
                t->GetGUID(&k, &sub);
                if (sub != PInvoke.MFVideoFormat_NV12) continue;
                FillInput(t, colors: true);
                if (_mft->SetInputType(_inId, t, 0).Succeeded) return;
                FillInput(t, colors: false); // część koderów nie zna macierzy / zakresu kolorów na wejściu
                if (_mft->SetInputType(_inId, t, 0).Succeeded) return;
            }
            catch { }
            finally { t->Release(); }
        }
        IMFMediaType* own = null;
        Com.Check(PInvoke.MFCreateMediaType(&own), "MFCreateMediaType");
        try
        {
            SetGuid(own, PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
            SetGuid(own, PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_NV12);
            FillInput(own, colors: true);
            if (_mft->SetInputType(_inId, own, 0).Succeeded) return;
            FillInput(own, colors: false);
            Com.Check(_mft->SetInputType(_inId, own, 0), "koder nie przyjął NV12");
        }
        finally { own->Release(); }
    }

    void FillInput(IMFMediaType* t, bool colors)
    {
        Set64(t, PInvoke.MF_MT_FRAME_SIZE, Pack(Width, Height));
        Set64(t, PInvoke.MF_MT_FRAME_RATE, Pack(Fps, 1));
        Set64(t, PInvoke.MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        Set32(t, PInvoke.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
        // procesor wideo robi BT.601 w zakresie 16–235 — tak samo jak dzisiejsza droga (libyuv w LiveKit), widzowie widzą te same kolory
        if (!colors)
        {
            var km = PInvoke.MF_MT_YUV_MATRIX; var kr = PInvoke.MF_MT_VIDEO_NOMINAL_RANGE;
            try { t->DeleteItem(&km); } catch { }
            try { t->DeleteItem(&kr); } catch { }
            return;
        }
        try { Set32(t, PInvoke.MF_MT_YUV_MATRIX, (uint)MFVideoTransferMatrix.MFVideoTransferMatrix_BT601); } catch { }
        try { Set32(t, PInvoke.MF_MT_VIDEO_NOMINAL_RANGE, (uint)MFNominalRange.MFNominalRange_16_235); } catch { }
    }

    static void SetGuid(IMFMediaType* t, Guid key, Guid v) => t->SetGUID(&key, &v);
    static void Set32(IMFMediaType* t, Guid key, uint v) => t->SetUINT32(&key, v);
    static void Set64(IMFMediaType* t, Guid key, ulong v) => t->SetUINT64(&key, v);

    void ReadSequenceHeader()
    {
        IMFMediaType* t = null;
        try
        {
            _mft->GetOutputCurrentType(_outId, &t);
            byte* buf = null; uint size = 0; var k = PInvoke.MF_MT_MPEG_SEQUENCE_HEADER;
            t->GetAllocatedBlob(&k, &buf, &size);
            if (buf is not null)
            {
                SequenceHeader = new ReadOnlySpan<byte>(buf, (int)size).ToArray();
                PInvoke.CoTaskMemFree(buf);
            }
        }
        catch { }
        finally { if (t is not null) t->Release(); }
    }

    // ───────────────────────── procesor wideo i tekstury ─────────────────────────

    void BuildTextures()
    {
        if (_d.NoVideo) return; // próba w CI: konwersja procesorem (CpuConvert), bez tekstur NV12
        for (var i = 0; i < Slots; i++)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT.DXGI_FORMAT_NV12,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 }, Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            ID3D11Texture2D* tex = null;
            try { _d.Device->CreateTexture2D(&desc, null, &tex); }
            catch
            {
                desc.BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET;
                _d.Device->CreateTexture2D(&desc, null, &tex);
            }
            _nv12[i] = tex;
        }
        if (!D3DInput)
        {
            var sd = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT.DXGI_FORMAT_NV12,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Usage = D3D11_USAGE.D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            ID3D11Texture2D* st = null;
            _d.Device->CreateTexture2D(&sd, null, &st);
            _staging = st;
        }
    }

    /// <summary>Procesor wideo dla źródła danego rozmiaru (tekstura z puli WGC) → NV12 w rozmiarze kodera.</summary>
    void BuildVp(int srcW, int srcH)
    {
        ReleaseVp();
        var cd = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputFrameRate = new DXGI_RATIONAL { Numerator = (uint)Fps, Denominator = 1 }, InputWidth = (uint)srcW, InputHeight = (uint)srcH,
            OutputFrameRate = new DXGI_RATIONAL { Numerator = (uint)Fps, Denominator = 1 }, OutputWidth = (uint)Width, OutputHeight = (uint)Height,
            Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_OPTIMAL_SPEED,
        };
        ID3D11VideoProcessorEnumerator* en = null;
        _d.Video->CreateVideoProcessorEnumerator(&cd, &en);
        _vpEnum = en;
        uint fin = 0, fout = 0;
        en->CheckVideoProcessorFormat(DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, &fin);
        en->CheckVideoProcessorFormat(DXGI_FORMAT.DXGI_FORMAT_NV12, &fout);
        if ((fin & 1) == 0 || (fout & 2) == 0) throw new GpuEncoderException("procesor wideo nie umie BGRA → NV12");
        ID3D11VideoProcessor* vp = null;
        _d.Video->CreateVideoProcessor(en, 0, &vp);
        _vp = vp;
        var vc = _d.VideoContext;
        vc->VideoProcessorSetStreamFrameFormat(vp, 0, D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        vc->VideoProcessorSetStreamAutoProcessingMode(vp, 0, false); // bez „ulepszeń” sterownika (wyostrzanie, odszumianie)
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs = default; // RGB pełny zakres
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs = default;
        outCs.Nominal_Range = 1; // 16–235, macierz BT.601 (YCbCr_Matrix = 0)
        vc->VideoProcessorSetStreamColorSpace(vp, 0, &inCs);
        vc->VideoProcessorSetOutputColorSpace(vp, &outCs);
        D3D11_VIDEO_COLOR black = default;
        black.RGBA.A = 1;
        vc->VideoProcessorSetOutputBackgroundColor(vp, false, &black);
        var full = new RECT { left = 0, top = 0, right = Width, bottom = Height };
        vc->VideoProcessorSetOutputTargetRect(vp, true, &full);
        for (var i = 0; i < Slots; i++)
        {
            var od = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D };
            ID3D11VideoProcessorOutputView* ov = null;
            _d.Video->CreateVideoProcessorOutputView((ID3D11Resource*)_nv12[i], en, &od, &ov);
            _outViews[i] = ov;
        }
        _vpSrcW = srcW; _vpSrcH = srcH;
    }

    void ReleaseVp()
    {
        for (var i = 0; i < Slots; i++) Com.Release(ref _outViews[i]);
        Com.Release(ref _vp);
        Com.Release(ref _vpEnum);
    }

    /// <summary>Obraz zachowuje proporcje: gdy okno ma inne niż koder (chwilę po zmianie rozmiaru), czarne pasy zamiast rozciągania.</summary>
    static RECT Dest(int cw, int ch, int w, int h)
    {
        if (cw <= 0 || ch <= 0) return new RECT { right = w, bottom = h };
        var k = Math.Min(w / (double)cw, h / (double)ch);
        var dw = Math.Min(w, (int)Math.Round(cw * k) & ~1); var dh = Math.Min(h, (int)Math.Round(ch * k) & ~1);
        if (w - dw <= 2) dw = w;
        if (h - dh <= 2) dh = h;
        var x = (w - dw) / 2 & ~1; var y = (h - dh) / 2 & ~1;
        return new RECT { left = x, top = y, right = x + dw, bottom = y + dh };
    }

    // ───────────────────────── kodowanie ─────────────────────────

    /// <summary>
    /// Klatka z Windows.Graphics.Capture: konwersja na karcie i do kodera. <paramref name="time100ns"/> — czas klatki (SystemRelativeTime).
    /// Wątek przechwytywania. Wyjątek = karta przestała działać (ScreenShare przechodzi na procesor).
    /// </summary>
    public void Encode(IDirect3DSurface surface, int contentW, int contentH, long time100ns, bool forceKey)
    {
        if (Failure is { } f) throw f;
        IntPtr unk = IntPtr.Zero;
        ID3D11Texture2D* src = null;
        try
        {
            unk = WinRT.MarshalInspectable<object>.FromManaged(surface);
            var acc = Com.QI<IDirect3DDxgiInterfaceAccess>((void*)unk);
            if (acc is null) throw new GpuEncoderException("klatka bez tekstury Direct3D");
            try { acc->GetInterface(Com.Iid<ID3D11Texture2D>(), (void**)&src); }
            finally { acc->Release(); }
            lock (_gate)
            {
                if (_disposed || _stop) return;
                D3D11_TEXTURE2D_DESC sd;
                src->GetDesc(&sd);
                var cw = Math.Min(contentW, (int)sd.Width); var ch = Math.Min(contentH, (int)sd.Height);
                IMFMediaBuffer* buf;
                if (_d.NoVideo) buf = CpuConvert(src, (int)sd.Width, (int)sd.Height, cw, ch);
                else
                {
                    var slot = _slot; _slot = (_slot + 1) % Slots;
                    lock (_d.Gate) Convert(src, (int)sd.Width, (int)sd.Height, cw, ch, slot);
                    buf = D3DInput ? SurfaceBuffer(slot) : ToMemory(slot);
                    _lastSlot = slot;
                }
                Submit(buf, time100ns, forceKey);
            }
            if (!Async) DrainSync();
        }
        finally
        {
            if (src is not null) src->Release();
            if (unk != IntPtr.Zero) Marshal.Release(unk);
        }
    }

    /// <summary>
    /// 6.10.1: ostatni obraz jeszcze raz (nieruchomy ekran: Windows nie przysyła nowych klatek). Spóźniony widz dostaje klatkę kluczową
    /// od razu, a nie dopiero przy ruchu na ekranie; raz na sekundę „odświeżenie” (prawie zerowa ramka). False = nie ma jeszcze obrazu.
    /// </summary>
    public bool Repeat(long time100ns, bool forceKey)
    {
        if (Failure is { } f) throw f;
        lock (_gate)
        {
            if (_disposed || _stop) return false;
            IMFMediaBuffer* buf;
            if (_d.NoVideo)
            {
                if (_lastCpu is null) return false;
                buf = null;
                Com.Check(PInvoke.MFCreateMemoryBuffer((uint)_lastCpu.Length, &buf), "MFCreateMemoryBuffer");
                byte* dst = null; uint max = 0, cur = 0;
                buf->Lock(&dst, &max, &cur);
                try { _lastCpu.AsSpan().CopyTo(new Span<byte>(dst, _lastCpu.Length)); }
                finally { buf->Unlock(); }
                buf->SetCurrentLength((uint)_lastCpu.Length);
            }
            else
            {
                if (_lastSlot < 0) return false;
                buf = D3DInput ? SurfaceBuffer(_lastSlot) : ToMemory(_lastSlot);
            }
            Submit(buf, time100ns, forceKey);
        }
        if (!Async) DrainSync();
        return true;
    }

    /// <summary>Próbka do kodera (pod blokadą): asynchroniczny — gdy prosi, inaczej czeka najnowsza; synchroniczny — od razu.</summary>
    void Submit(IMFMediaBuffer* buf, long time100ns, bool forceKey)
    {
        if (forceKey) Set(typeof(CODECAPI_AVEncVideoForceKeyFrame).GUID, U4(1), "klatka kluczowa");
        var sample = MakeSample(buf, time100ns);
        if (Async)
        {
            if (_needInput > 0) { _needInput--; Input(sample); sample->Release(); }
            else { if (_pending is not null) _pending->Release(); _pending = sample; } // koder jeszcze nie prosi — czeka najnowsza
        }
        else
        {
            try
            {
                var hr = _mft->ProcessInput(_inId, sample, 0);
                if (hr == Mf.NotAccepting) { DrainSync(); hr = _mft->ProcessInput(_inId, sample, 0); }
                Com.Check(hr, "koder nie przyjął klatki");
            }
            finally { sample->Release(); }
        }
        Interlocked.Increment(ref _frames);
    }

    int _lastSlot = -1;
    byte[]? _lastCpu;

    /// <summary>Czas „teraz” w tej samej skali co SystemRelativeTime klatek Windows.Graphics.Capture (licznik QPC, jednostki 100 ns).</summary>
    public static long Now100ns() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    void Convert(ID3D11Texture2D* src, int texW, int texH, int cw, int ch, int slot)
    {
        var vc = _d.VideoContext;
        var input = src;
        if (_copyMode) input = CopyOf(src, texW, texH);
        if (_vp is null || _vpSrcW != texW || _vpSrcH != texH) BuildVp(texW, texH);
        ID3D11VideoProcessorInputView* iv = null;
        var ivd = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { FourCC = 0, ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D };
        try { _d.Video->CreateVideoProcessorInputView((ID3D11Resource*)input, _vpEnum, &ivd, &iv); }
        catch when (!_copyMode)
        {
            // tekstur z przechwytywania nie zawsze da się podać procesorowi wideo — wtedy kopia na karcie (bez procesora)
            _copyMode = true;
            input = CopyOf(src, texW, texH);
            _d.Video->CreateVideoProcessorInputView((ID3D11Resource*)input, _vpEnum, &ivd, &iv);
        }
        try
        {
            var srcRect = new RECT { left = 0, top = 0, right = cw, bottom = ch };
            var dst = Dest(cw, ch, Width, Height);
            vc->VideoProcessorSetStreamSourceRect(_vp, 0, true, &srcRect);
            vc->VideoProcessorSetStreamDestRect(_vp, 0, true, &dst);
            var stream = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = true, pInputSurface = iv };
            vc->VideoProcessorBlt(_vp, _outViews[slot], 0, 1, &stream);
        }
        finally { iv->Release(); }
    }

    ID3D11Texture2D* CopyOf(ID3D11Texture2D* src, int w, int h)
    {
        if (_copy is null || _copyW != w || _copyH != h)
        {
            Com.Release(ref _copy);
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            ID3D11Texture2D* t = null;
            _d.Device->CreateTexture2D(&desc, null, &t);
            _copy = t; _copyW = w; _copyH = h;
        }
        _d.Context->CopyResource((ID3D11Resource*)_copy, (ID3D11Resource*)src);
        return _copy;
    }

    IMFMediaBuffer* SurfaceBuffer(int slot)
    {
        IMFMediaBuffer* buf = null;
        Com.Check(PInvoke.MFCreateDXGISurfaceBuffer(Com.Iid<ID3D11Texture2D>(), (IUnknown*)_nv12[slot], 0, false, &buf), "bufor tekstury");
        var b2 = Com.QI<IMF2DBuffer>(buf);
        uint len = (uint)(Width * Height * 3 / 2);
        if (b2 is not null) { try { b2->GetContiguousLength(&len); } catch { } b2->Release(); }
        buf->SetCurrentLength(len);
        return buf;
    }

    /// <summary>Próbka kodera z bufora (bufor oddajemy — próbka trzyma własną referencję).</summary>
    IMFSample* MakeSample(IMFMediaBuffer* buf, long time100ns)
    {
        IMFSample* s = null;
        try
        {
            Com.Check(PInvoke.MFCreateSample(&s), "MFCreateSample");
            s->AddBuffer(buf);
            s->SetSampleTime(time100ns);
            s->SetSampleDuration(10_000_000L / Fps);
            return s;
        }
        catch { if (s is not null) s->Release(); throw; }
        finally { buf->Release(); }
    }

    /// <summary>
    /// Tylko próba w CI (urządzenie bez procesora wideo, programowy koder): BGRA → NV12 procesorem (BT.601 16–235, najbliższy piksel).
    /// U użytkowników nigdy — bez procesora wideo karta nie koduje (GpuDevice zgłasza błąd, transmisja idzie dzisiejszą drogą).
    /// </summary>
    IMFMediaBuffer* CpuConvert(ID3D11Texture2D* src, int texW, int texH, int cw, int ch)
    {
        if (_cpuStaging is null || _cpuW != texW || _cpuH != texH)
        {
            Com.Release(ref _cpuStaging);
            var sd = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)texW, Height = (uint)texH, MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, Usage = D3D11_USAGE.D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };
            ID3D11Texture2D* st = null;
            _d.Device->CreateTexture2D(&sd, null, &st);
            _cpuStaging = st; _cpuW = texW; _cpuH = texH;
        }
        var size = (uint)(Width * Height * 3 / 2);
        IMFMediaBuffer* buf = null;
        Com.Check(PInvoke.MFCreateMemoryBuffer(size, &buf), "MFCreateMemoryBuffer");
        lock (_d.Gate)
        {
            _d.Context->CopyResource((ID3D11Resource*)_cpuStaging, (ID3D11Resource*)src);
            D3D11_MAPPED_SUBRESOURCE m;
            _d.Context->Map((ID3D11Resource*)_cpuStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &m);
            try
            {
                byte* dst = null; uint max = 0, cur = 0;
                buf->Lock(&dst, &max, &cur);
                try
                {
                    var p = (byte*)m.pData; var pitch = (long)m.RowPitch;
                    cw = Math.Max(1, cw); ch = Math.Max(1, ch);
                    var uv = dst + (long)Width * Height;
                    for (var y = 0; y < Height; y++)
                    {
                        var row = p + pitch * Math.Min(ch - 1, y * ch / Height);
                        var yo = dst + (long)y * Width;
                        for (var x = 0; x < Width; x++)
                        {
                            var px = row + 4L * Math.Min(cw - 1, x * cw / Width);
                            int b = px[0], g = px[1], r = px[2];
                            yo[x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                            if ((y & 1) == 0 && (x & 1) == 0)
                            {
                                var o = uv + (long)(y / 2) * Width + x;
                                o[0] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                                o[1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                            }
                        }
                    }
                }
                finally
                {
                    if (_lastCpu is null || _lastCpu.Length != size) _lastCpu = new byte[size];
                    new ReadOnlySpan<byte>(dst, (int)size).CopyTo(_lastCpu); // do powtórki przy nieruchomym ekranie
                    buf->Unlock();
                }
            }
            finally { _d.Context->Unmap((ID3D11Resource*)_cpuStaging, 0); }
        }
        buf->SetCurrentLength(size);
        return buf;
    }

    /// <summary>Koder bez tekstur (programowy): NV12 z karty do pamięci (kopia przez teksturę pomocniczą).</summary>
    IMFMediaBuffer* ToMemory(int slot)
    {
        var size = (uint)(Width * Height * 3 / 2);
        IMFMediaBuffer* buf = null;
        Com.Check(PInvoke.MFCreateMemoryBuffer(size, &buf), "MFCreateMemoryBuffer");
        lock (_d.Gate)
        {
            _d.Context->CopyResource((ID3D11Resource*)_staging, (ID3D11Resource*)_nv12[slot]);
            D3D11_MAPPED_SUBRESOURCE m;
            _d.Context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &m);
            try
            {
                byte* dst = null; uint max = 0, cur = 0;
                buf->Lock(&dst, &max, &cur);
                try
                {
                    var p = (byte*)m.pData;
                    for (var y = 0; y < Height; y++) Buffer.MemoryCopy(p + (long)y * m.RowPitch, dst + (long)y * Width, Width, Width);
                    var uv = p + (long)m.RowPitch * Height; var duv = dst + (long)Width * Height;
                    for (var y = 0; y < Height / 2; y++) Buffer.MemoryCopy(uv + (long)y * m.RowPitch, duv + (long)y * Width, Width, Width);
                }
                finally { buf->Unlock(); }
            }
            finally { _d.Context->Unmap((ID3D11Resource*)_staging, 0); }
        }
        buf->SetCurrentLength(size);
        return buf;
    }

    void Input(IMFSample* s)
    {
        var hr = _mft->ProcessInput(_inId, s, 0);
        if (hr.Failed && hr != Mf.NotAccepting) throw new GpuEncoderException("koder nie przyjął klatki", hr.Value);
    }

    /// <summary>Wymuszenie klatki kluczowej przy następnej klatce (prośba widza przez LiveKit).</summary>
    public void ForceKeyframe() { lock (_gate) if (!_disposed) Set(typeof(CODECAPI_AVEncVideoForceKeyFrame).GUID, U4(1), "klatka kluczowa"); }

    /// <summary>Nowa przepływność w trakcie (ocena łącza). False = koder jej nie zmienia.</summary>
    public bool SetBitrate(uint bps)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            Bitrate = bps;
            return Set(typeof(CODECAPI_AVEncCommonMeanBitRate).GUID, U4(bps), "przepływność");
        }
    }

    // ───────────────────────── wynik kodera ─────────────────────────

    void EventLoop()
    {
        try
        {
            while (!_stop)
            {
                IMFMediaEvent* ev = null;
                var hr = _events->GetEvent(0, &ev);
                if (hr.Failed) { if (!_stop) Fail(new GpuEncoderException("koder przestał wysyłać zdarzenia", hr.Value)); return; }
                uint type = 0; HRESULT st = default;
                try { ev->GetType(&type); ev->GetStatus(&st); }
                finally { ev->Release(); }
                if (_stop) return;
                if (st.Failed) { Fail(new GpuEncoderException($"błąd kodera (zdarzenie {type})", st.Value)); return; }
                switch (type)
                {
                    case METransformNeedInput:
                        lock (_gate)
                        {
                            if (_disposed || _stop) return;
                            if (_pending is not null) { var p = _pending; _pending = null; try { Input(p); } finally { p->Release(); } }
                            else _needInput++;
                        }
                        break;
                    case METransformHaveOutput:
                        for (var i = 0; i < 4 && DrainOne() == Drain.StreamChanged; i++) { }
                        break;
                    case MEError:
                        Fail(new GpuEncoderException("koder zgłosił błąd")); return;
                }
            }
        }
        catch (Exception ex) { if (!_stop) Fail(ex); }
    }

    void Fail(Exception ex)
    {
        Failure ??= ex;
        App.Log("Transmisja (karta): " + ex.Message);
    }

    void DrainSync() { for (var i = 0; i < 32 && DrainOne() != Drain.NeedInput; i++) { } }

    enum Drain { NeedInput, Frame, StreamChanged }

    /// <summary>Jedna ramka z kodera (ProcessOutput).</summary>
    Drain DrainOne()
    {
        byte[]? data = null; long time = 0;
        lock (_gate)
        {
            if (_disposed || _mft is null) return Drain.NeedInput;
            IMFSample* own = null;
            if (!_providesSamples)
            {
                IMFMediaBuffer* b = null;
                Com.Check(PInvoke.MFCreateMemoryBuffer(_outSize, &b), "bufor wyjścia");
                Com.Check(PInvoke.MFCreateSample(&own), "MFCreateSample");
                own->AddBuffer(b); b->Release();
            }
            MFT_OUTPUT_DATA_BUFFER ob = default;
            ob.dwStreamID = _outId; ob.pSample = own;
            uint status = 0;
            var hr = _mft->ProcessOutput(0, 1, &ob, &status);
            if (ob.pEvents is not null) ob.pEvents->Release();
            try
            {
                if (hr == Mf.NeedMoreInput) return Drain.NeedInput;
                if (hr == Mf.StreamChange)
                {
                    // koder zmienił typ wyjścia (np. Intel przy starcie) — przyjmujemy jego propozycję
                    IMFMediaType* t = null;
                    if (_mft->GetOutputAvailableType(_outId, 0, &t).Succeeded && t is not null) { try { _mft->SetOutputType(_outId, t, 0); } finally { t->Release(); } }
                    ReadSequenceHeader();
                    return Drain.StreamChanged;
                }
                Com.Check(hr, "koder nie oddał ramki");
                var s = ob.pSample;
                if (s is null) return Drain.NeedInput;
                IMFMediaBuffer* cb = null;
                s->ConvertToContiguousBuffer(&cb);
                try
                {
                    byte* p = null; uint max = 0, len = 0;
                    cb->Lock(&p, &max, &len);
                    try { data = new ReadOnlySpan<byte>(p, (int)len).ToArray(); }
                    finally { cb->Unlock(); }
                }
                finally { cb->Release(); }
                try { s->GetSampleTime(&time); } catch { }
                if (s != own) s->Release();
            }
            finally { if (own is not null) own->Release(); }
        }
        if (data is { Length: > 0 })
        {
            var n = Interlocked.Increment(ref _outputs);
            if (TestFailAfter > 0 && n >= TestFailAfter) { Fail(new GpuEncoderException("próba awarii karty (CI)")); return Drain.NeedInput; }
            if (TestStallAfter > 0 && n >= TestStallAfter) return Drain.Frame; // ramka „ginie” — strażnik ma zauważyć ciszę
            try { Output?.Invoke(this, data, time); } catch (Exception ex) { App.Log("Transmisja (karta, wysyłanie): " + ex.Message); }
        }
        return Drain.Frame;
    }

    // ───────────────────────── koniec ─────────────────────────

    /// <param name="final">false = ten koder nie ruszył, próbujemy następnego z listy (stan od nowa).</param>
    void Teardown(bool final)
    {
        _stop = true;
        if (_events is not null)
        {
            // obudzenie wątku czekającego na zdarzenie, potem zamknięcie kodera (IMFShutdown) — GetEvent wraca z MF_E_SHUTDOWN
            var empty = Guid.Empty;
            try { _events->QueueEvent(MEUnknown, &empty, Mf.S_OK, null); } catch { }
        }
        var sh = _mft is null ? null : Com.QI<IMFShutdown>(_mft);
        if (sh is not null) { try { sh->Shutdown(); } catch { } sh->Release(); }
        var th = _thread; _thread = null;
        var joined = th is null || th == Thread.CurrentThread || th.Join(1500);
        lock (_gate)
        {
            if (!joined) { App.Log("Transmisja (karta): wątek kodera nie skończył się — koder zostaje w pamięci"); _disposed = true; return; }
            if (_pending is not null) { _pending->Release(); _pending = null; }
            Com.Release(ref _events);
            Com.Release(ref _codec);
            Com.Release(ref _mft);
            if (final) { _disposed = true; return; }
            _stop = false; _needInput = 0; Async = false; D3DInput = false; _providesSamples = false; SequenceHeader = null;
        }
    }

    public void Dispose()
    {
        Teardown(final: true);
        lock (_gate)
        {
            if (_act is not null) { try { _act->ShutdownObject(); } catch { } }
            Com.Release(ref _act);
            ReleaseVp();
            for (var i = 0; i < Slots; i++) Com.Release(ref _nv12[i]);
            Com.Release(ref _staging);
            Com.Release(ref _copy);
            Com.Release(ref _cpuStaging);
        }
    }
}
