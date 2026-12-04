using LiveKit.Proto;
using LiveKit.Rtc;

namespace GibCord.Core.Voice;

/// <summary>
/// 6.10: transmisja ekranu z gotowym H.264 (koder karty graficznej w oknie) — <see cref="VoiceEngine.StartEncodedScreenShare"/>.
/// Okno podaje całe ramki Annex-B (<see cref="Push"/>) i co chwilę odbiera podpowiedzi LiveKit (<see cref="TakeFeedback"/>):
/// prośbę o klatkę kluczową i docelową przepływność. Biblioteka chce jednego „producenta” — wywołania są szeregowane.
/// Po zatrzymaniu transmisji, rozłączeniu albo przejściu na procesor ramki przepadają bez błędu.
/// </summary>
public sealed class EncodedScreen
{
    readonly VoiceEngine _owner;
    EncodedVideoSource _src;
    readonly object _lock = new();
    bool _closed;

    internal EncodedScreen(VoiceEngine owner, EncodedVideoSource src, int width, int height, int fps)
    {
        _owner = owner; _src = src; Width = width; Height = height; Fps = fps;
        Keys = new KeyframeSchedule(Environment.TickCount64);
    }

    public int Fps { get; }
    /// <summary>6.10.1: zaplanowane klatki kluczowe (po publikacji i po nowym widzu) — wchodzą do <see cref="TakeFeedback"/>.</summary>
    internal KeyframeSchedule Keys { get; private set; }
    /// <summary>6.10.1: ile razy ścieżkę opublikowano od nowa (ten sam obiekt dla okna — podmienia się tylko źródło w bibliotece).</summary>
    public int Republished { get; private set; }

    /// <summary>6.10.1: nowa publikacja tej samej transmisji — nowe źródło LiveKit, liczniki sprawdzania i plan klatek kluczowych od nowa.</summary>
    internal void Swap(EncodedVideoSource src)
    {
        EncodedVideoSource old;
        lock (_lock)
        {
            old = _src; _src = src;
            Keys = new KeyframeSchedule(Environment.TickCount64);
            Check.Reset();
            SimulateWrongCodec = false;
            Republished++;
        }
        try { old.Dispose(); } catch { }
    }
    /// <summary>6.10.1: sprawdzanie, czy LiveKit naprawdę wysyła podawane ramki.</summary>
    internal EncodedSendCheck Check { get; } = new();
    /// <summary>Tylko testy: ramki idą jako VP8 do ścieżki H.264 — LiveKit odrzuca każdą („frame codec does not match sender codec”), jak w CI 4.12.</summary>
    internal bool SimulateWrongCodec { get; set; }

    /// <summary>Rozmiar obrazu przy publikacji (ramki mogą potem mieć inny — po zmianie rozmiaru okna).</summary>
    public int Width { get; }
    public int Height { get; }
    public long Accepted { get; private set; }
    public long Dropped { get; private set; }
    public long Keyframes { get; private set; }
    /// <summary>Ta transmisja już się skończyła (zatrzymana, rozłączona albo przeszła na procesor).</summary>
    public bool Closed { get { lock (_lock) return _closed || !_owner.IsCurrent(this); } }

    /// <summary>Jedna ramka (access unit) Annex-B; <paramref name="tsUs"/> rośnie razem z obrazem. False = biblioteka ją odrzuciła albo transmisja się skończyła.</summary>
    public bool Push(byte[] annexB, int width, int height, bool key, long tsUs)
    {
        lock (_lock)
        {
            if (_closed || !_owner.IsCurrent(this)) return false;
            try
            {
                var ok = _src.CaptureFrame(new EncodedVideoFrame(annexB, width, height, SimulateWrongCodec ? VideoCodec.Vp8 : VideoCodec.H264,
                    key ? EncodedFrameType.EncodedFrameKey : EncodedFrameType.EncodedFrameDelta, tsUs, null));
                if (ok) { Accepted++; if (key) Keyframes++; } else Dropped++;
                return ok;
            }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { Dropped++; return false; }
        }
    }

    /// <summary>
    /// Podpowiedzi od ostatniego wywołania: prośba o klatkę kluczową (od LiveKit albo z planu: po publikacji, po nowym widzu),
    /// docelowa przepływność (b/s) i klatki na sekundę z oceny łącza.
    /// </summary>
    public (bool Key, ulong? Bps, double? Fps) TakeFeedback()
    {
        var planned = Keys.Due(Environment.TickCount64);
        lock (_lock)
        {
            if (_closed) return default;
            try
            {
                var f = _src.TakeFeedback();
                return (f.KeyframeRequested || planned, f.RateControl is { } rc ? (ulong)rc.TargetBitrateBps : null, f.RateControl is { } r2 ? r2.FramerateFps : null);
            }
            catch { return (planned, null, null); }
        }
    }

    internal void Close()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            try { _src.Dispose(); } catch { }
        }
    }
}
