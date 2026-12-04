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
    readonly EncodedVideoSource _src;
    readonly object _lock = new();
    bool _closed;

    internal EncodedScreen(VoiceEngine owner, EncodedVideoSource src, int width, int height)
    {
        _owner = owner; _src = src; Width = width; Height = height;
    }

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
                var ok = _src.CaptureFrame(new EncodedVideoFrame(annexB, width, height, VideoCodec.H264,
                    key ? EncodedFrameType.EncodedFrameKey : EncodedFrameType.EncodedFrameDelta, tsUs, null));
                if (ok) { Accepted++; if (key) Keyframes++; } else Dropped++;
                return ok;
            }
            catch (ObjectDisposedException) { return false; }
            catch (InvalidOperationException) { Dropped++; return false; }
        }
    }

    /// <summary>Podpowiedzi od ostatniego wywołania: prośba o klatkę kluczową, docelowa przepływność (b/s) i klatki na sekundę z oceny łącza.</summary>
    public (bool Key, ulong? Bps, double? Fps) TakeFeedback()
    {
        lock (_lock)
        {
            if (_closed) return default;
            try
            {
                var f = _src.TakeFeedback();
                return (f.KeyframeRequested, f.RateControl is { } rc ? (ulong)rc.TargetBitrateBps : null, f.RateControl is { } r2 ? r2.FramerateFps : null);
            }
            catch { return default; }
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
