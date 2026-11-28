using LiveKit.Proto;

namespace GibCord.Core.Voice;

/// <summary>
/// 6.6.2: którą warstwę oglądanej transmisji pobierać, zależnie od tego, jak duży jest jej obraz na ekranie.
/// Nadawca wysyła kilka warstw (pełna, 720p, 360p) — serwer przesyła nam tylko tę, o którą prosimy, więc mały podgląd
/// albo obraz, którego w ogóle nie widać, to dużo mniej danych (u nas i na łączu serwera). Gdy nikt nie chce pełnej
/// warstwy, nadawca przestaje ją wysyłać (dynacast).
/// Okna (scena, okienko transmisji) zgłaszają wysokość obrazu w pikselach ekranu; liczy się największa ze świeżych
/// zgłoszeń (≤ 1,5 s). Brak świeżych zgłoszeń = obrazu nie widać → najniższa warstwa.
/// W górę zmieniamy od razu (np. pełny ekran), w dół dopiero po 2 s — żeby nie skakało przy przeciąganiu okna.
/// </summary>
public sealed class ScreenViewPicker
{
    public const int LowMaxHeight = 540, MediumMaxHeight = 1000;
    public const long FreshMs = 1500, DownAfterMs = 2000;

    readonly Dictionary<string, (int H, long At)> _src = [];
    long _downSince = -1;

    /// <summary>Warstwa, o którą teraz prosimy (na starcie pełna — tak zaczyna też serwer).</summary>
    public VideoQuality Current { get; private set; } = VideoQuality.High;

    public static VideoQuality For(int deviceHeight) =>
        deviceHeight <= 0 ? VideoQuality.Low : deviceHeight <= LowMaxHeight ? VideoQuality.Low : deviceHeight <= MediumMaxHeight ? VideoQuality.Medium : VideoQuality.High;

    static int Rank(VideoQuality q) => q switch { VideoQuality.Low => 0, VideoQuality.Medium => 1, _ => 2 };

    /// <summary>Wysokość obrazu po wpasowaniu w ramkę (Stretch.Uniform): przy wąskiej ramce obraz 16:9 jest niższy niż ramka.</summary>
    public static int Fitted(int boxW, int boxH, int frameW, int frameH) =>
        boxW <= 0 || boxH <= 0 ? 0 : frameW > 0 && frameH > 0 ? (int)Math.Min(boxH, (long)boxW * frameH / frameW) : boxH;

    public void Report(string source, int deviceHeight, long now) => _src[source] = (deviceHeight, now);

    /// <summary>Przelicza warstwę; true, gdy się zmieniła (trzeba wysłać prośbę do serwera).</summary>
    public bool Update(long now)
    {
        var h = 0;
        foreach (var (_, (sh, at)) in _src) if (now - at <= FreshMs && sh > h) h = sh;
        var want = For(h);
        if (Rank(want) > Rank(Current)) { Current = want; _downSince = -1; return true; }
        if (want == Current) { _downSince = -1; return false; }
        if (_downSince < 0) { _downSince = now; return false; }
        if (now - _downSince < DownAfterMs) return false;
        Current = want; _downSince = -1;
        return true;
    }
}
