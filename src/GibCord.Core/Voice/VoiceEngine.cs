using System.Collections.Concurrent;
using System.Threading.Channels;
using LiveKit.Proto;
using LiveKit.Rtc;
using Room = LiveKit.Rtc.Room;
using RoomOptions = LiveKit.Rtc.RoomOptions;
using TrackPublishOptions = LiveKit.Rtc.TrackPublishOptions;
using AudioEncodingOptions = LiveKit.Rtc.AudioEncodingOptions;
using VideoEncodingOptions = LiveKit.Rtc.VideoEncodingOptions;
using AudioFrame = LiveKit.Rtc.AudioFrame;
using VideoFrame = LiveKit.Rtc.VideoFrame;
using AudioStream = LiveKit.Rtc.AudioStream;
using VideoStream = LiveKit.Rtc.VideoStream;
using AudioSource = LiveKit.Rtc.AudioSource;
using VideoSource = LiveKit.Rtc.VideoSource;
using Participant = LiveKit.Rtc.Participant;
using E2EEOptions = LiveKit.Rtc.E2EEOptions;
using KeyProviderOptions = LiveKit.Rtc.KeyProviderOptions;

namespace GibCord.Core.Voice;

/// <summary>Dane do połączenia z serwerem głosu (ramka <c>voice_media</c> albo POST /voice/token).</summary>
/// <summary>6.4: <c>E2ee</c> — pokój szyfrowany (rozmowa prywatna zaczęta przez klienta, który umie szyfrować).</summary>
public sealed record VoiceMedia(long ChannelId, string Url, string Token, string Room, string Identity, bool E2ee = false);

public enum VoiceState { Idle, Connecting, Connected, Reconnecting }

/// <summary>
/// Rozmowa głosowa przez serwer LiveKit (dźwięk idzie: ja → serwer → reszta osób, bez połączeń „każdy z każdym”).
/// Okno podaje próbki z mikrofonu (<see cref="PushMic"/>) i pobiera zmiksowany dźwięk do głośników (<see cref="ReadOutput"/>);
/// wszystko inne — przetwarzanie, bramka głosu, subskrypcje, obraz — dzieje się tutaj. Działa też na Linuksie (testy).
/// </summary>
public sealed class VoiceEngine : IAsyncDisposable
{
    public const int Rate = 48000, FrameSamples = 480; // 10 ms
    const int Prebuffer = Rate * 40 / 1000, MaxLatency = Rate * 200 / 1000;
    const double SpeakDb = -48, SpeakHoldMs = 300;

    readonly object _gate = new();
    readonly ConcurrentDictionary<string, RemoteAudio> _audio = new();
    readonly ConcurrentDictionary<string, VideoFeed> _feeds = new();
    readonly ConcurrentDictionary<long, long> _remoteLoudAt = new();
    readonly HashSet<long> _watching = [];
    readonly Dictionary<long, ScreenViewPicker> _views = []; // 6.6.2: uid → którą warstwę transmisji pobierać (wg wielkości obrazu)
    System.Threading.Timer? _viewTimer;
    readonly System.Threading.Channels.Channel<AudioFrame> _micQ = System.Threading.Channels.Channel.CreateBounded<AudioFrame>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    readonly float[] _micAcc = new float[FrameSamples];
    readonly float[] _revAcc = new float[FrameSamples];
    int _micFill, _revFill;
    Room? _room;
    AudioSource? _src;
    LocalAudioTrack? _micTrack;
    string? _micSid;
    AudioProcessingModule? _apm;
    (bool Ns, bool Ec, bool Agc) _apmCfg;
    // 6.8: tłumienie szumów AI (RNNoise) i bramka VAD — tworzone i używane na wątku mikrofonu (MicFrame)
    Rnnoise? _rnn;
    VadGate? _vadGate;
    bool _rnnBroken;
    Task? _micPump;
    CancellationTokenSource? _cts;
    VoiceMedia? _media;
    int _bitrate = 64;
    bool _camerasVisible = true;
    bool _videoPaused;
    bool _clientLeaving;
    double _noiseFloor = -60, _micDb = -100;
    long _micLoudAt, _lastOpenAt, _pttUpAt;
    bool _pttWasDown;
    // udostępnianie ekranu
    VideoSource? _screenSrc;
    EncodedScreen? _screenEncoded; // 6.10: gotowe H.264 z karty graficznej (zamiast _screenSrc)
    LocalVideoTrack? _screenTrack;
    string? _screenSid;
    AudioSource? _screenAudioSrc;
    LocalAudioTrack? _screenAudioTrack;
    string? _screenAudioSid;
    // kamera
    VideoSource? _camSrc;
    LocalVideoTrack? _camTrack;
    string? _camSid;

    // 6.4: szyfrowanie od końca do końca (wspólny klucz rozmowy, jak na stronie)
    GibCord.Core.E2ee.E2eeKey? _e2ee;
    int _e2eeSlot;
    /// <summary>Klucze w pierścieniu (także „na zapas” po wymianie) — podane przed połączeniem trafiają do LiveKit zaraz po nim.</summary>
    readonly ConcurrentDictionary<int, GibCord.Core.E2ee.E2eeKey> _ring = new();
    readonly ConcurrentDictionary<long, EncryptionState> _crypt = new();
    /// <summary>Połączenie jest szyfrowane (pokój z kluczem rozmowy).</summary>
    public bool Encrypted => _e2ee is not null && _room is not null;
    /// <summary>Stan szyfrowania u danej osoby (Ok, DecryptionFailed, MissingKey…) — null, gdy LiveKit jeszcze nic nie zgłosił.</summary>
    public EncryptionState? CryptStateOf(long uid) => _crypt.TryGetValue(uid, out var st) ? st : null;
    /// <summary>Nie da się odszyfrować dźwięku / obrazu osoby (zły albo brak klucza) — wątek w tle.</summary>
    public event Action<long>? DecryptTrouble;
    /// <summary>Kiedy LiveKit ostatnio zgłosił „Ok” (odszyfrowana ramka) dla osoby — bramka dźwięku i obrazu w szyfrowanej rozmowie.</summary>
    readonly ConcurrentDictionary<long, long> _okAt = new();
    /// <summary>
    /// Ścieżka z szyfrowanej rozmowy gra / pokazuje się dopiero, gdy wiadomo, że odszyfrowanie działa: pierwsze ramki po subskrypcji
    /// mogą przejść, zanim LiveKit podłączy odszyfrowanie — zaszyfrowane bajty w dekoderze dają głośny szum. Otwieramy, gdy:
    /// LiveKit zgłosi „Ok” dla tej osoby po subskrypcji; albo osoba już była „Ok” i minęła 1 s (nowa ścieżka, np. dźwięk transmisji);
    /// albo minęły 3 s bez żadnego zgłoszenia (zapas — wtedy odszyfrowanie dawno jest podłączone i złe ramki odrzuca samo).
    /// </summary>
    internal bool Decrypted(long uid, long subscribedAt)
    {
        if (_e2ee is null) return true; // pokój bez szyfrowania
        var age = Environment.TickCount64 - subscribedAt;
        if (_okAt.TryGetValue(uid, out var ok)) return ok >= subscribedAt || age >= 1000;
        return age >= 3000 && !_crypt.ContainsKey(uid);
    }

    public VoiceOptions Options { get; set; } = new();
    /// <summary>6.2 zmieniacz głosu: efekt na moim mikrofonie (null = bez).</summary>
    public VoiceFx Fx { get; } = new(Rate);
    /// <summary>6.2 odsłuch: słyszę siebie tak, jak słyszą mnie inni (z efektem).</summary>
    public bool FxMonitor { get => _fxMonitor; set { _fxMonitor = value; _mon.Clear(); } }
    bool _fxMonitor;
    readonly SampleRing _mon = new(Rate / 2);
    readonly float[] _fxBuf = new float[FrameSamples];
    public VoiceState State { get; private set; } = VoiceState.Idle;
    public long ChannelId => _media?.ChannelId ?? 0;
    public string? RoomName => _media?.Room;
    public long MyId { get; private set; }
    public bool Muted { get; private set; }
    public bool Deafened { get; private set; }
    /// <summary>Serwer pozwala mówić (brak wyciszenia przez moderatora / uprawnienia „Mówienie”).</summary>
    public bool CanSpeak { get; private set; } = true;
    public bool CanStream { get; private set; } = true;
    /// <summary>Jakość połączenia: 3 świetna, 2 dobra, 1 słaba, 0 zerwane.</summary>
    public int Quality { get; private set; } = 3;
    /// <summary>Klawisz „naciśnij, aby mówić” wciśnięty (ustawia okno).</summary>
    public bool PttDown { get; set; }
    /// <summary>Poziom mikrofonu po przetworzeniu (dBFS) — do paska w ustawieniach.</summary>
    public double MicDb => _micDb;
    /// <summary>Obecny próg bramki głosu (dB).</summary>
    public double Threshold => Options.AutoSens ? Math.Clamp(_noiseFloor + 14, -62, -24) : Options.Sens;
    public bool Transmitting => Environment.TickCount64 - Interlocked.Read(ref _micLoudAt) < SpeakHoldMs && !Muted && CanSpeak;
    public bool ScreenSharing => _screenTrack is not null;
    public bool CameraOn => _camTrack is not null;
    public IReadOnlyCollection<long> Watching { get { lock (_gate) return [.. _watching]; } }
    public IEnumerable<VideoFeed> Feeds => _feeds.Values;
    public int RemoteAudioCount => _audio.Count;
    /// <summary>Do testów: ile ramek dźwięku odrzuciła bramka odszyfrowania.</summary>
    internal int GatedFrames => _audio.Values.Sum(a => a.Dropped);

    /// <summary>Zmiana stanu: połączenie, uprawnienia, lista obrazów (wątek w tle).</summary>
    public event Action? Changed;
    /// <summary>Wpis do dziennika technicznego (np. tłumienie szumów AI przestało działać) — wątek w tle.</summary>
    public event Action<string>? Note;
    /// <summary>6.8: tryb tłumienia szumów, który właśnie działa na mikrofonie ("off" | "browser" | "ai" | "max").</summary>
    public string NoiseActive => _rnnBroken && Options.NoiseEff is "ai" or "max" ? "browser" : Options.NoiseEff;
    /// <summary>Rozłączenie, którego nie zleciliśmy (np. moderator, zerwane połączenie) — powód po polsku.</summary>
    public event Action<string, bool>? Dropped;

    void Raise() { try { Changed?.Invoke(); } catch { } }

    // ───────────────────────── połączenie ─────────────────────────

    /// <param name="e2ee">6.4: klucz rozmowy szyfrowanej (null = bez szyfrowania).</param>
    public async Task ConnectAsync(VoiceMedia media, int bitrateKbps, bool muted, bool deafened, CancellationToken ct = default, GibCord.Core.E2ee.E2eeKey? e2ee = null)
    {
        if (_room is { IsConnected: true } && _media?.Room == media.Room && (_e2ee is null) == (e2ee is null))
        {
            _media = media; // nowy token na później (np. ponowne łączenie)
            if (e2ee is not null && e2ee != _e2ee) SetE2eeKey(e2ee, true);
            return;
        }
        await DisconnectAsync().ConfigureAwait(false);
        _media = media;
        _bitrate = bitrateKbps <= 0 ? 64 : Math.Clamp(bitrateKbps, 8, MaxBitrateKbps);
        MyId = long.TryParse(media.Identity, out var me) ? me : 0;
        Muted = muted || deafened;
        Deafened = deafened;
        CanSpeak = true; CanStream = true; Quality = 3;
        _clientLeaving = false;
        _ring.Clear();
        if (e2ee is not null) _ring[e2ee.Slot] = e2ee;
        _e2ee = e2ee;
        _e2eeSlot = e2ee?.Slot ?? 0;
        State = VoiceState.Connecting;
        Raise();
        var room = new Room();
        Wire(room);
        _room = room;
        _cts = new CancellationTokenSource();
        try
        {
            var opts = new RoomOptions { AutoSubscribe = false, Dynacast = true, AdaptiveStream = false, JoinRetries = 2 };
            if (e2ee is not null)
            {
                // jak ExternalE2EEKeyProvider na stronie: wspólny klucz, bez „zapadki” (ratchet), błędy odszyfrowania bez limitu, 16 miejsc na klucze
                opts.E2EE = new E2EEOptions
                {
                    EncryptionType = EncryptionType.Gcm,
                    KeyProviderOptions = new KeyProviderOptions { SharedKey = e2ee.Material, RatchetWindowSize = 0, FailureTolerance = -1, KeyRingSize = GibCord.Core.E2ee.E2eeKey.RingSize },
                };
            }
            await room.ConnectAsync(media.Url, media.Token, opts, ct).ConfigureAwait(false);
        }
        catch
        {
            if (ReferenceEquals(_room, room)) { _room = null; _media = null; State = VoiceState.Idle; }
            try { room.Dispose(); } catch { }
            Raise();
            throw;
        }
        if (!ReferenceEquals(_room, room)) return; // w międzyczasie rozłączono
        if (e2ee is not null) InstallRing(); // klucze na swoich miejscach w pierścieniu (z opcji klucz trafia na miejsce 0)
        State = VoiceState.Connected;
        _connectedAt = Environment.TickCount64;
        foreach (var p in room.RemoteParticipants.Values) ApplySubscriptions(p);
        _viewTimer?.Dispose();
        _viewTimer = new System.Threading.Timer(_ => { try { TickViews(); } catch { } }, null, 500, 500);
        Raise();
        _micPump = Task.Run(() => MicPump(_cts.Token));
        await PublishMic().ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        var room = _room;
        _room = null;
        _clientLeaving = true;
        _cts?.Cancel();
        _cts = null;
        foreach (var a in _audio.Values) a.Dispose();
        _audio.Clear();
        _feeds.Clear();
        _screenRetries.Clear(); _retryAt.Clear();
        _remoteLoudAt.Clear();
        _viewTimer?.Dispose(); _viewTimer = null;
        lock (_gate) { _watching.Clear(); _views.Clear(); }
        _micTrack = null; _micSid = null;
        _screenTrack = null; _screenSid = null; _screenAudioTrack = null; _screenAudioSid = null;
        var cam = _camSrc; _camSrc = null; _camTrack = null; _camSid = null;
        try { cam?.Dispose(); } catch { }
        var src = _src; _src = null;
        var ss = _screenSrc; _screenSrc = null;
        var se = _screenEncoded; _screenEncoded = null;
        var sas = _screenAudioSrc; _screenAudioSrc = null;
        while (_micQ.Reader.TryRead(out _)) { }
        if (room is not null)
        {
            try { await room.DisconnectAsync().ConfigureAwait(false); } catch { }
            try { room.Dispose(); } catch { }
        }
        try { src?.Dispose(); } catch { }
        try { ss?.Dispose(); } catch { }
        se?.Close();
        try { sas?.Dispose(); } catch { }
        if (_micPump is { } pump) { try { await pump.ConfigureAwait(false); } catch { } }
        _micPump = null;
        _media = null;
        _e2ee = null;
        _ring.Clear();
        _crypt.Clear();
        _okAt.Clear();
        if (State != VoiceState.Idle) { State = VoiceState.Idle; Raise(); }
    }

    // ───────────────────────── 6.4: szyfrowanie ─────────────────────────

    /// <summary>
    /// Nowy klucz rozmowy na jego miejscu w pierścieniu. <paramref name="switchNow"/>: od razu szyfruj nim swoje ścieżki
    /// (false — na razie tylko odszyfrowanie; przełączenie przez <see cref="UseE2eeKey"/>, np. lider po 1,5 s).
    /// </summary>
    public void SetE2eeKey(GibCord.Core.E2ee.E2eeKey key, bool switchNow)
    {
        Install(key);
        if (switchNow) UseE2eeKey(key);
        Raise();
    }

    void Install(GibCord.Core.E2ee.E2eeKey key)
    {
        if (_ring.TryGetValue(key.Slot, out var have) && have == key && _room is not { IsConnected: true }) return;
        _ring[key.Slot] = key;
        if (_room is { IsConnected: true } && _room.E2EEManager?.KeyProvider is { } kp)
        {
            try { kp.SetSharedKey(key.Material, key.Slot); }
            catch (Exception) { }
        }
    }

    void InstallRing()
    {
        if (_room?.E2EEManager?.KeyProvider is not { } kp) return;
        foreach (var k in _ring.Values)
        {
            try { kp.SetSharedKey(k.Material, k.Slot); } catch (Exception) { }
        }
        ApplyKeyIndex();
    }

    /// <summary>Do dziennika i testów: stan szyfrowania (menedżer, szyfratory ścieżek, stany osób).</summary>
    public string E2eeDebug()
    {
        if (_room?.E2EEManager is not { } mgr) return "bez menedżera E2EE";
        try
        {
            var fcs = mgr.GetFrameCryptors();
            return $"włączone={mgr.Enabled} klucz={_e2ee?.Index}/{_e2eeSlot} szyfratory=[{string.Join("; ", fcs.Select(f => $"{f.ParticipantIdentity}:{f.TrackSid}:{(f.Enabled ? "on" : "off")}:{f.KeyIndex}"))}] stany=[{string.Join("; ", _crypt.Select(kv => $"{kv.Key}:{kv.Value}"))}]";
        }
        catch (Exception ex) { return "błąd: " + ex.Message; }
    }

    /// <summary>Szyfruj moje ścieżki kluczem o tym numerze (odbiorcy biorą numer z każdej ramki).</summary>
    public void UseE2eeKey(GibCord.Core.E2ee.E2eeKey key)
    {
        if (!_ring.TryGetValue(key.Slot, out var have) || have != key) Install(key);
        _e2ee = key;
        _e2eeSlot = key.Slot;
        ApplyKeyIndex();
    }

    void ApplyKeyIndex()
    {
        if (_e2ee is null || _room is not { } room || room.E2EEManager is not { } mgr) return;
        var me = _media?.Identity;
        try
        {
            foreach (var fc in mgr.GetFrameCryptors())
                if (fc.ParticipantIdentity == me && fc.KeyIndex != _e2eeSlot) fc.SetKeyIndex(_e2eeSlot);
        }
        catch (Exception) { }
    }

    void Wire(Room room)
    {
        room.LocalTrackPublished += (_, _) => { if (ReferenceEquals(_room, room)) ApplyKeyIndex(); }; // 6.4: nowa ścieżka (kamera, ekran) też bieżącym kluczem
        // 6.10.1: ktoś zaczął oglądać moją transmisję z gotowym H.264 — klatka kluczowa od razu i jeszcze raz po chwili (nie czekamy na jego prośbę)
        room.LocalTrackSubscribed += (_, e) =>
        {
            if (ReferenceEquals(_room, room) && _screenEncoded is { } enc && e.Publication?.Sid == _screenSid) enc.Keys.NewViewer(Environment.TickCount64);
        };
        room.E2EEStateChanged += (_, e) =>
        {
            if (!ReferenceEquals(_room, room) || Uid(e.Participant) is not long u || e.Participant?.Identity == _media?.Identity) return;
            var was = _crypt.TryGetValue(u, out var w) ? w : (EncryptionState?)null;
            _crypt[u] = e.State;
            if (e.State == EncryptionState.Ok) _okAt[u] = Environment.TickCount64;
            if (e.State is EncryptionState.DecryptionFailed or EncryptionState.MissingKey) { try { DecryptTrouble?.Invoke(u); } catch { } }
            if (was != e.State) Raise();
        };
        room.TrackPublished += (_, e) => { if (ReferenceEquals(_room, room)) Decide(e.Publication, e.Participant); };
        room.TrackSubscribed += (_, e) => { if (ReferenceEquals(_room, room)) OnSubscribed(e.Track, e.Publication, e.Participant); };
        room.TrackUnsubscribed += (_, e) => Remove(e.Publication.Sid);
        room.TrackUnpublished += (_, e) => Remove(e.Publication.Sid);
        room.ParticipantDisconnected += (_, p) =>
        {
            foreach (var pub in p.TrackPublications.Values) Remove(pub.Sid);
            if (Uid(p) is long u) { _remoteLoudAt.TryRemove(u, out long _); _crypt.TryRemove(u, out EncryptionState _); _okAt.TryRemove(u, out long _); }
        };
        room.ConnectionQualityChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.Participant, room.LocalParticipant) && e.Participant?.Identity != _media?.Identity) return;
            Quality = e.Quality switch { ConnectionQuality.QualityExcellent => 3, ConnectionQuality.QualityGood => 2, ConnectionQuality.QualityPoor => 1, _ => 0 };
            Raise();
        };
        room.Reconnecting += (_, _) => { if (ReferenceEquals(_room, room)) { State = VoiceState.Reconnecting; Raise(); } };
        room.Reconnected += (_, _) => { if (ReferenceEquals(_room, room)) { State = VoiceState.Connected; Raise(); } };
        room.ParticipantPermissionsChanged += (_, e) =>
        {
            if (e.Participant?.Identity != _media?.Identity || e.Permissions is not { } perm) return;
            var speak = perm.CanPublish && (perm.CanPublishSources.Count == 0 || perm.CanPublishSources.Contains(TrackSource.SourceMicrophone));
            var stream = perm.CanPublish && (perm.CanPublishSources.Count == 0 || perm.CanPublishSources.Contains(TrackSource.SourceScreenshare));
            var was = CanSpeak;
            CanSpeak = speak; CanStream = stream;
            if (!speak) while (_micQ.Reader.TryRead(out AudioFrame? _)) { }
            if (speak && !was && ReferenceEquals(_room, room)) _ = PublishMic();
            if (!stream && _screenTrack is not null) _ = StopScreenShare();
            Raise();
        };
        room.Disconnected += (_, reason) =>
        {
            if (!ReferenceEquals(_room, room)) return; // rozłączyliśmy sami
            var leaving = _clientLeaving;
            _ = Task.Run(async () =>
            {
                await DisconnectAsync().ConfigureAwait(false);
                if (leaving || reason == DisconnectReason.ClientInitiated) return;
                var (text, final) = reason switch
                {
                    DisconnectReason.ParticipantRemoved => ("Rozłączono z kanału głosowego", false),
                    DisconnectReason.RoomDeleted or DisconnectReason.RoomClosed => ("Kanał głosowy został zamknięty", true),
                    DisconnectReason.DuplicateIdentity => ("Dołączono do rozmowy na innym urządzeniu", true),
                    DisconnectReason.ServerShutdown => ("Serwer głosu uruchamia się ponownie", false),
                    _ => ("Zerwane połączenie z serwerem głosu", false),
                };
                try { Dropped?.Invoke(text, final); } catch { }
            });
        };
    }

    static long? Uid(Participant? p) => p is not null && long.TryParse(p.Identity, out var u) ? u : null;

    // ───────────────────────── subskrypcje (oglądanie na żądanie) ─────────────────────────

    void ApplySubscriptions(Participant p)
    {
        foreach (var pub in p.TrackPublications.Values)
            if (pub is RemoteTrackPublication rp) Decide(rp, p);
    }

    void Decide(RemoteTrackPublication pub, Participant p)
    {
        var uid = Uid(p) ?? 0;
        bool want;
        lock (_gate)
            want = pub.Source switch
            {
                TrackSource.SourceMicrophone => true,
                TrackSource.SourceCamera => _camerasVisible && !_videoPaused,
                TrackSource.SourceScreenshare => _watching.Contains(uid) && !_videoPaused,
                TrackSource.SourceScreenshareAudio => _watching.Contains(uid),
                _ => false,
            };
        try { if (pub.IsSubscribed != want) pub.SetSubscribed(want); } catch { }
    }

    void Resubscribe(long uid)
    {
        if (_room is not { } room) return;
        foreach (var p in room.RemoteParticipants.Values)
            if (Uid(p) == uid) ApplySubscriptions(p);
    }

    /// <summary>Zacznij oglądać transmisję osoby (obraz + dźwięk ekranu).</summary>
    public void Watch(long uid) { lock (_gate) _watching.Add(uid); _screenRetries.TryRemove(uid, out _); Resubscribe(uid); Raise(); }
    public void Unwatch(long uid) { lock (_gate) { _watching.Remove(uid); _views.Remove(uid); } Resubscribe(uid); Raise(); }
    public bool IsWatching(long uid) { lock (_gate) return _watching.Contains(uid); }

    /// <summary>
    /// 6.4.2: okna nie widać (schowane, zasłonięte grą) — obrazu z kamer i transmisji nie pobieramy ani nie dekodujemy.
    /// Dźwięk transmisji gra dalej; po pokazaniu okna obraz wraca sam (po ok. sekundzie).
    /// </summary>
    public void SetVideoPaused(bool on)
    {
        lock (_gate) { if (_videoPaused == on) return; _videoPaused = on; }
        if (_room is { } room) foreach (var p in room.RemoteParticipants.Values) ApplySubscriptions(p);
    }

    // ───────────────────────── 6.6.2: jakość oglądanej transmisji wg wielkości obrazu ─────────────────────────

    /// <summary>
    /// Okno zgłasza (przy rysowaniu klatki), że obraz transmisji osoby <paramref name="uid"/> jest widoczny w miejscu
    /// <paramref name="source"/> („scena”, „okienko”) i ma <paramref name="deviceHeight"/> pikseli ekranu wysokości.
    /// Serwer przesyła wtedy tylko pasującą warstwę (patrz <see cref="ScreenViewPicker"/>).
    /// </summary>
    public void ReportScreenView(long uid, string source, int deviceHeight)
    {
        bool changed; VideoQuality q;
        lock (_gate)
        {
            if (!_watching.Contains(uid)) return;
            if (!_views.TryGetValue(uid, out var v)) _views[uid] = v = new ScreenViewPicker();
            var now = Environment.TickCount64;
            v.Report(source, deviceHeight, now);
            changed = v.Update(now); q = v.Current;
        }
        if (changed) ApplyView(uid, q);
    }

    /// <summary>Warstwa, o którą prosimy dla transmisji osoby: „low”, „medium” albo „high” (do raportu czujnika cięcia).</summary>
    public string ScreenLayer(long uid)
    {
        lock (_gate) return !_views.TryGetValue(uid, out var v) ? "high" : v.Current switch { VideoQuality.Low => "low", VideoQuality.Medium => "medium", _ => "high" };
    }

    void TickViews()
    {
        List<(long Uid, VideoQuality Q)>? apply = null;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            foreach (var (uid, v) in _views) if (v.Update(now)) (apply ??= []).Add((uid, v.Current));
        }
        if (apply is not null) foreach (var (uid, q) in apply) ApplyView(uid, q);
        CheckStuckScreens(Environment.TickCount64);
    }

    // ───────────────────────── 6.10.1: oglądana transmisja bez obrazu ─────────────────────────

    public const int StuckScreenMs = 4000, MaxScreenRetries = 3;
    readonly ConcurrentDictionary<long, int> _screenRetries = new();
    readonly ConcurrentDictionary<string, long> _retryAt = new();

    /// <summary>Ile razy ponawialiśmy subskrypcję transmisji osoby, bo przez 4 s nie było obrazu (raport „odnowienia”).</summary>
    public int ScreenRetries(long uid) => _screenRetries.TryGetValue(uid, out var n) ? n : 0;

    /// <summary>
    /// Oglądam transmisję, a przez <see cref="StuckScreenMs"/> ms od subskrypcji nie przyszła ani jedna klatka — subskrypcja od nowa
    /// (serwer prosi nadawcę o klatkę kluczową dla nowego widza). Najwyżej <see cref="MaxScreenRetries"/> razy na osobę, co 4 s.
    /// Nieruchomy ekran po pierwszej klatce to nie problem — liczy się tylko „nic od początku”.
    /// </summary>
    void CheckStuckScreens(long now)
    {
        if (_room is not { } room || _videoPaused) return;
        foreach (var f in _feeds.Values)
        {
            if (!f.Screen || f.Sequence > 0 || now - f.SubscribedAt < StuckScreenMs) continue;
            if (ScreenRetries(f.UserId) >= MaxScreenRetries || !IsWatching(f.UserId)) continue;
            if (_retryAt.TryGetValue(f.TrackSid, out var t) && now - t < StuckScreenMs) continue;
            RemoteTrackPublication? pub = null;
            foreach (var p in room.RemoteParticipants.Values)
                foreach (var x in p.TrackPublications.Values)
                    if (x is RemoteTrackPublication rp && rp.Sid == f.TrackSid) pub = rp;
            if (pub is null) continue;
            _retryAt[f.TrackSid] = now;
            var n = _screenRetries.AddOrUpdate(f.UserId, 1, (_, c) => c + 1);
            try { Note?.Invoke($"Oglądanie: {StuckScreenMs / 1000} s bez obrazu transmisji osoby {f.UserId} — subskrypcja od nowa ({n}. raz)"); } catch { }
            var uid = f.UserId;
            _ = Task.Run(async () =>
            {
                try
                {
                    pub.SetSubscribed(false);
                    await Task.Delay(300).ConfigureAwait(false);
                    if (IsWatching(uid) && !_videoPaused && ReferenceEquals(_room, room)) pub.SetSubscribed(true);
                }
                catch { }
            });
        }
    }

    void ApplyView(long uid, VideoQuality q)
    {
        if (_room is not { } room) return;
        foreach (var p in room.RemoteParticipants.Values)
        {
            if (Uid(p) != uid) continue;
            foreach (var pub in p.TrackPublications.Values)
                if (pub is RemoteTrackPublication rp && rp.Source == TrackSource.SourceScreenshare && rp.IsSubscribed)
                    try { rp.SetVideoQuality(q); } catch { } // transmisja bez warstw (np. ze starej aplikacji) — nie ma czego wybierać
        }
    }

    /// <summary>Kamery pobieramy tylko, gdy widok kanału jest na ekranie.</summary>
    public void SetCamerasVisible(bool on)
    {
        lock (_gate) { if (_camerasVisible == on) return; _camerasVisible = on; }
        if (_room is { } room) foreach (var p in room.RemoteParticipants.Values) ApplySubscriptions(p);
    }

    void OnSubscribed(Track track, RemoteTrackPublication pub, Participant p)
    {
        var uid = Uid(p) ?? 0;
        if (track.Kind == TrackKind.KindAudio)
        {
            var ra = new RemoteAudio(uid, pub.Source == TrackSource.SourceScreenshareAudio, this);
            if (!_audio.TryAdd(pub.Sid, ra)) { ra.Dispose(); return; }
            ra.Start(track);
        }
        else if (track.Kind == TrackKind.KindVideo)
        {
            var feed = new VideoFeed { UserId = uid, Screen = pub.Source == TrackSource.SourceScreenshare, TrackSid = pub.Sid, Source = track, SubscribedAt = Environment.TickCount64 };
            if (!_feeds.TryAdd(pub.Sid, feed)) return;
            if (feed.Screen) // 6.6.2: nowa subskrypcja zaczyna od pełnej warstwy — przypominamy, o którą prosimy
            {
                VideoQuality? q = null;
                lock (_gate) if (_views.TryGetValue(uid, out var v)) q = v.Current;
                if (q is { } qq && qq != VideoQuality.High) try { pub.SetVideoQuality(qq); } catch { }
            }
            var ct = _cts?.Token ?? CancellationToken.None;
            var since = Environment.TickCount64;
            _ = Task.Run(async () =>
            {
                try
                {
                    // 6.4.2: bez przeliczania do BGRA w bibliotece (postać z dekodera, ok. 2,7× mniej danych na klatkę) — patrz VideoFeed
                    using var vs = new VideoStream(track, null, 1);
                    var open = false;
                    await foreach (var ev in vs.WithCancellation(ct).ConfigureAwait(false))
                    {
                        if (!_feeds.ContainsKey(pub.Sid)) break;
                        if (!open && !(open = Decrypted(uid, since))) continue; // 6.4: bez obrazu z nieodszyfrowanych ramek
                        feed.Put(ev.Frame);
                    }
                }
                catch { }
            }, ct);
            Raise();
        }
    }

    void Remove(string sid)
    {
        if (_audio.TryRemove(sid, out var a)) a.Dispose();
        if (_feeds.TryRemove(sid, out _)) Raise();
    }

    // ───────────────────────── mikrofon ─────────────────────────

    async Task PublishMic()
    {
        var room = _room;
        if (room?.LocalParticipant is not { } lp || _micTrack is not null || !CanSpeak) return;
        try
        {
            _src ??= new AudioSource(Rate, 1, 200);
            var track = LocalAudioTrack.Create("microphone", _src);
            var pub = await lp.PublishTrackAsync(track, new TrackPublishOptions
            {
                Source = TrackSource.SourceMicrophone, Dtx = true, Red = true,
                AudioEncoding = new AudioEncodingOptions { MaxBitrate = (uint)(_bitrate * 1000) },
            }).ConfigureAwait(false);
            _micTrack = track;
            _micSid = pub.Sid;
            ApplyKeyIndex();
            if (Muted) track.Mute();
        }
        catch (Exception)
        {
            // brak uprawnienia do mówienia (np. wyciszenie przez moderatora) — słuchamy dalej
            CanSpeak = false;
            Raise();
        }
    }

    public void SetMuted(bool muted)
    {
        Muted = muted || Deafened;
        try { if (Muted) _micTrack?.Mute(); else _micTrack?.Unmute(); } catch { }
        if (Muted) while (_micQ.Reader.TryRead(out _)) { }
        Raise();
    }

    public void SetDeafened(bool deafened)
    {
        Deafened = deafened;
        SetMuted(deafened || Options.Muted);
    }

    /// <summary>6.9: najwyższa jakość dźwięku kanału (kb/s) — tyle pozwala ustawić serwer.</summary>
    public const int MaxBitrateKbps = 384;
    /// <summary>6.9: przepływność kamery 720p (b/s).</summary>
    public const uint CameraHdBitrate = 1_700_000;

    /// <summary>Zmiana jakości kanału (kb/s) — działa od następnego połączenia z kanałem.</summary>
    public void SetBitrate(int kbps) => _bitrate = Math.Clamp(kbps, 8, MaxBitrateKbps);

    AudioProcessingModule? Apm()
    {
        // 6.8: filtr szumów WebRTC w trybie „Zwykła” i „AI Max” (jak filtr przeglądarki na stronie); w „AI” szumy wycina sam RNNoise
        var noise = NoiseActive;
        var cfg = (noise is "browser" or "max", Options.EchoCancellation, Options.AutoGain);
        if (cfg == _apmCfg && (_apm is not null || cfg == (false, false, false))) return _apm;
        try { _apm?.Dispose(); } catch { }
        _apm = null;
        _apmCfg = cfg;
        if (cfg == (false, false, false)) return null;
        try
        {
            _apm = new AudioProcessingModule(cfg.Item2, cfg.Item1, true, cfg.Item3);
            _apm.SetStreamDelayMs(60);
        }
        catch { _apm = null; }
        return _apm;
    }

    /// <summary>6.8: RNNoise i bramka dla obecnego trybu (null — tryb bez AI albo biblioteka nie działa). Tylko wątek mikrofonu.</summary>
    (Rnnoise Rnn, VadGate Gate)? Ai()
    {
        var mode = NoiseActive;
        if (mode is not ("ai" or "max"))
        {
            if (_rnn is not null) { _rnn.Dispose(); _rnn = null; _vadGate = null; }
            return null;
        }
        if (_rnn is null)
        {
            try { _rnn = new Rnnoise(); }
            catch (Exception ex) { RnnFailed(ex); return null; }
        }
        if (_vadGate?.Mode != mode) _vadGate = new VadGate(mode);
        return (_rnn, _vadGate);
    }

    /// <summary>Biblioteka RNNoise zawiodła: do końca działania aplikacji zwykłe tłumienie (nigdy cisza zamiast głosu) + wpis do dziennika.</summary>
    void RnnFailed(Exception ex)
    {
        _rnnBroken = true;
        try { _rnn?.Dispose(); } catch { }
        _rnn = null; _vadGate = null;
        try { Note?.Invoke("Tłumienie szumów AI nie działa (" + ex.Message + ") — zostaje zwykłe tłumienie"); } catch { }
    }

    /// <summary>
    /// Próbki z mikrofonu (mono, 48 kHz, −1…1), dowolnej długości — wątek nagrywania.
    /// Tnie na ramki 10 ms, przetwarza (szumy, echo, głośność), pilnuje bramki i wysyła.
    /// </summary>
    public void PushMic(ReadOnlySpan<float> samples)
    {
        var gain = (float)Math.Clamp(Options.InputGain, 0, 2);
        foreach (var s in samples)
        {
            _micAcc[_micFill++] = s * gain;
            if (_micFill == FrameSamples) { _micFill = 0; MicFrame(); }
        }
    }

    void MicFrame()
    {
        var pcm = new short[FrameSamples];
        for (var i = 0; i < FrameSamples; i++) pcm[i] = Pcm.ToShort(_micAcc[i]);
        var frame = new AudioFrame(pcm, Rate, 1, FrameSamples);
        try { Apm()?.ProcessStream(frame); } catch { } // echo, (zwykłe tłumienie szumów), automatyczna głośność
        if (Ai() is { } ai) // 6.8: szumy AI po usunięciu echa, przed bramką i wysyłką
        {
            try
            {
                var vad = ai.Rnn.Process(frame.DataMutable);
                ai.Gate.Apply(frame.DataMutable, vad); // między słowami ściszenie (AI −24 dB, AI Max −50 dB)
            }
            catch (Exception ex) { RnnFailed(ex); }
        }
        var db = Pcm.Db(frame.Data);
        _micDb = db;
        var now = Environment.TickCount64;
        // szum tła: szybko w dół, powoli w górę (≈ 3 dB/s)
        _noiseFloor = db < _noiseFloor ? db * 0.3 + _noiseFloor * 0.7 : _noiseFloor + 0.03;
        _noiseFloor = Math.Clamp(_noiseFloor, -90, -20);
        bool open;
        if (Options.Mode == "ptt")
        {
            if (PttDown) { open = true; _pttWasDown = true; }
            else
            {
                if (_pttWasDown) { _pttUpAt = now; _pttWasDown = false; }
                open = now - _pttUpAt < Math.Clamp(Options.PttReleaseMs, 0, 2000);
            }
        }
        else
        {
            if (db > Threshold) _lastOpenAt = now;
            open = now - _lastOpenAt < SpeakHoldMs;
        }
        var send = !Muted && CanSpeak && _src is not null && _micTrack is not null;
        if (open && send && db > SpeakDb - 6) Interlocked.Exchange(ref _micLoudAt, now);
        if (!send) return;
        if (!open) frame.DataMutable.Clear(); // cisza (DTX wysyła wtedy prawie nic)
        if (Fx.Effect is not null) // 6.2: efekt za bramką — ogon pogłosu wybrzmiewa też po zamknięciu bramki
        {
            var d = frame.DataMutable;
            for (var i = 0; i < FrameSamples; i++) _fxBuf[i] = d[i] / 32768f;
            Fx.Process(_fxBuf);
            for (var i = 0; i < FrameSamples; i++) d[i] = Pcm.ToShort(_fxBuf[i]);
        }
        if (_fxMonitor) _mon.Write(frame.Data);
        _micQ.Writer.TryWrite(frame);
    }

    async Task MicPump(CancellationToken ct)
    {
        try
        {
            while (await _micQ.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                while (_micQ.Reader.TryRead(out var f))
                {
                    var src = _src;
                    if (src is null) continue;
                    try { await src.CaptureFrameAsync(f, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    catch { }
                }
        }
        catch (OperationCanceledException) { }
    }

    // ───────────────────────── głośniki ─────────────────────────

    /// <summary>Zmiksowany dźwięk wszystkich osób (mono, 48 kHz) — wątek odtwarzania.</summary>
    public void ReadOutput(Span<float> dst)
    {
        dst.Clear();
        if (!Deafened)
        {
            var master = (float)Math.Clamp(Options.OutputVolume, 0, 2);
            foreach (var a in _audio.Values)
            {
                if (Options.UserMuted.Contains(a.UserId)) { a.Ring.Clear(); continue; }
                var g = master * (float)Options.VolumeOf(a.UserId) * (a.Screen ? (float)Math.Clamp(Options.StreamVolume, 0, 2) : 1f);
                a.Ring.MixInto(dst, g, Prebuffer, MaxLatency);
            }
            if (_fxMonitor) _mon.MixInto(dst, master * .9f, Prebuffer, MaxLatency); // 6.2 odsłuch
            for (var i = 0; i < dst.Length; i++) dst[i] = Pcm.SoftClip(dst[i]);
        }
        // to, co gra w głośnikach, trafia do usuwania echa
        if (_apm is { } apm && Options.EchoCancellation)
            foreach (var s in dst)
            {
                _revAcc[_revFill++] = s;
                if (_revFill < FrameSamples) continue;
                _revFill = 0;
                var pcm = new short[FrameSamples];
                for (var i = 0; i < FrameSamples; i++) pcm[i] = Pcm.ToShort(_revAcc[i]);
                try { apm.ProcessReverseStream(new AudioFrame(pcm, Rate, 1, FrameSamples)); } catch { }
            }
    }

    // ───────────────────────── kto mówi ─────────────────────────

    internal void Heard(long uid, double db)
    {
        var now = Environment.TickCount64;
        if (db > SpeakDb) _remoteLoudAt[uid] = now;
        _remoteDb[uid] = (db, now);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<long, (double Db, long At)> _remoteDb = new();

    /// <summary>Głośność mówienia 0–1 (do pulsującej obwódki): −50 dB = 0, −15 dB = 1. Dla mnie: mikrofon, gdy nadaje.</summary>
    public double Level(long uid)
    {
        if (State == VoiceState.Idle) return 0;
        static double Norm(double db) => Math.Clamp((db + 50) / 35, 0, 1);
        if (uid == MyId) return Transmitting ? Norm(_micDb) : 0;
        return _remoteDb.TryGetValue(uid, out var v) && Environment.TickCount64 - v.At < 250 ? Norm(v.Db) : 0;
    }

    /// <summary>Czy osoba właśnie mówi (zielona obwódka). Dla mnie: czy mikrofon właśnie nadaje.</summary>
    public bool IsSpeaking(long uid)
    {
        if (State == VoiceState.Idle) return false;
        if (uid == MyId) return Transmitting;
        return _remoteLoudAt.TryGetValue(uid, out var t) && Environment.TickCount64 - t < SpeakHoldMs;
    }

    /// <summary>Ile osób słyszymy (z działającym dźwiękiem) — do testów i diagnostyki.</summary>
    public IReadOnlyList<long> AudibleUsers => [.. _audio.Values.Where(a => !a.Screen).Select(a => a.UserId).Distinct()];

    // ───────────────────────── udostępnianie ekranu ─────────────────────────

    /// <summary>Docelowe klatki na sekundę i wysokość nadawanego ekranu (czujnik cięcia).</summary>
    public int ScreenFps { get; private set; }
    public int ScreenHeight { get; set; }

    /// <summary>25.11.2026 czujnik cięcia: statystyki WebRTC mojego ekranu (null) albo oglądanego ekranu osoby <paramref name="fromUid"/>.</summary>
    public async Task<IReadOnlyList<LiveKit.Proto.RtcStats>?> ScreenStats(long? fromUid = null)
    {
        Track? t = fromUid is { } u ? _feeds.Values.FirstOrDefault(f => f.Screen && f.UserId == u)?.Source : _screenTrack;
        if (t is null) return null;
        try { return [.. await t.GetStatsAsync().ConfigureAwait(false)]; } catch { return null; }
    }

    /// <summary>
    /// Przepływność transmisji ekranu (maksimum) wg rozmiaru obrazu i klatek na sekundę — 6.6 (nowy serwer): jak w płatnych komunikatorach.
    /// Ta sama dla drogi procesorem i kartą graficzną (6.10).
    /// </summary>
    public static uint ScreenBitrate(int width, int height, int fps) =>
        (uint)(width * height >= 2560 * 1440 ? (fps > 30 ? 12_000_000 : 9_000_000) : width * height >= 1920 * 1080 ? (fps > 30 ? 8_000_000 : 6_000_000) : (fps > 30 ? 4_500_000 : 3_000_000));

    /// <summary>Zaczyna transmisję: zwraca funkcję, do której okno podaje klatki BGRA (szer., wys.).</summary>
    public async Task<Action<byte[], int, int>?> StartScreenShare(int width, int height, int fps, bool withAudio)
    {
        var room = _room;
        if (room?.LocalParticipant is not { } lp) return null;
        await StopScreenShare().ConfigureAwait(false);
        await PublishCpuScreen(lp, width, height, fps).ConfigureAwait(false);
        if (withAudio) await PublishScreenAudio(lp).ConfigureAwait(false);
        Raise();
        return CpuScreenPush();
    }

    /// <summary>
    /// 6.10: transmisja z GOTOWYM H.264 — koduje karta graficzna w oknie (Media Foundation), tu tylko publikacja (EncodedVideoSource,
    /// jedna warstwa, bez simulcastu). Zwraca obiekt, któremu okno podaje ramki i od którego bierze prośby o klatkę kluczową i przepływność.
    /// W rozmowie szyfrowanej szyfruje LiveKit (jak każdą ścieżkę) — ramki muszą przejść przez <see cref="H264AnnexB.Prepare(ReadOnlySpan{byte}, H264Params, out bool)"/>
    /// (4-bajtowe kody startu, bez AUD/SEI, slice_type 2), inaczej widzowie ich nie odszyfrują.
    /// </summary>
    public async Task<EncodedScreen?> StartEncodedScreenShare(int width, int height, int fps, bool withAudio)
    {
        var room = _room;
        if (room?.LocalParticipant is not { } lp) return null;
        await StopScreenShare().ConfigureAwait(false);
        // 6.10.1: tuż po wejściu do rozmowy trwa jeszcze negocjacja mikrofonu — publikacja w jej trakcie potrafiła dostać VP8 zamiast H.264
        var settle = 1500 - (Environment.TickCount64 - _connectedAt);
        if (settle > 0) await Task.Delay((int)settle).ConfigureAwait(false);
        if (!ReferenceEquals(_room, room)) return null;
        var (enc, track) = NewEncodedScreen(width, height, fps);
        try
        {
            var pub = await lp.PublishTrackAsync(track, EncodedPublishOptions(width, height, fps)).ConfigureAwait(false);
            _screenEncoded = enc; _screenTrack = track; _screenSid = pub.Sid;
        }
        catch { enc.Close(); throw; }
        ScreenFps = fps; ScreenHeight = height;
        if (withAudio) await PublishScreenAudio(lp).ConfigureAwait(false);
        Raise();
        _ = VerifyEncodedCodec(enc);
        return enc;
    }

    (EncodedScreen, LocalVideoTrack) NewEncodedScreen(int width, int height, int fps)
    {
        var src = new EncodedVideoSource(width, height);
        return (new EncodedScreen(this, src, width, height, fps), LocalVideoTrack.Create("screen", src));
    }

    static TrackPublishOptions EncodedPublishOptions(int width, int height, int fps) => new()
    {
        Source = TrackSource.SourceScreenshare, Simulcast = false, VideoCodec = VideoCodec.H264,
        VideoEncoder = VideoEncoderBackend.EncoderBackendPreEncoded,
        VideoEncoding = new VideoEncodingOptions { MaxBitrate = ScreenBitrate(width, height, fps), MaxFramerate = (uint)fps },
    };

    /// <summary>
    /// 6.10.1: czy LiveKit naprawdę wysyła gotowe H.264 tej transmisji (statystyki nadawcy: kodek i zakodowane ramki).
    /// Null = w porządku albo za wcześnie; inaczej powód („zly-kodek:vp8”, „nie-wysyla”) — wtedy <see cref="RepublishEncodedScreen"/>.
    /// </summary>
    public async Task<string?> CheckEncodedScreen()
    {
        var enc = _screenEncoded;
        if (enc is null || enc.Closed) return null;
        var stats = await ScreenStats().ConfigureAwait(false);
        var s = stats is null ? null : StreamProbe.Read(stats, true);
        if (!ReferenceEquals(enc, _screenEncoded)) return null;
        return enc.Check.Add(Environment.TickCount64, enc.Accepted, s?.Codec, s?.Frames ?? 0);
    }

    /// <summary>Do dziennika: kodek, koder i liczniki nadawanej ścieżki obrazu.</summary>
    public async Task<string> ScreenSendDiag()
    {
        var stats = await ScreenStats().ConfigureAwait(false);
        var s = stats is null ? null : StreamProbe.Read(stats, true);
        return s is null ? "brak statystyk nadawcy" : $"kodek {s.Codec ?? "?"}, koder {s.Impl ?? "?"}, zakodowane {s.Frames}, wysłane {s.Bytes} B, {s.W}×{s.H}";
    }

    /// <summary>
    /// 6.10.1: ścieżka gotowego H.264 nie wysyła (np. wynegocjowany inny kodek) — publikujemy ją od nowa (nowa negocjacja), dźwięk ekranu
    /// zostaje, a okno dalej podaje ramki do tego samego <see cref="EncodedScreen"/> (podmienia się tylko źródło w bibliotece). Przed publikacją
    /// chwila przerwy, żeby nie trafić w trwającą negocjację. False = transmisja w międzyczasie się skończyła albo publikacja nie wyszła.
    /// </summary>
    public async Task<bool> RepublishEncodedScreen()
    {
        await _republishGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_room?.LocalParticipant is not { } lp || _screenEncoded is not { } enc) return false;
            var sid = _screenSid;
            _screenTrack = null; _screenSid = null;
            if (sid is not null) { try { await lp.UnpublishTrackAsync(sid).ConfigureAwait(false); } catch { } }
            await Task.Delay(500).ConfigureAwait(false);
            if (!ReferenceEquals(_screenEncoded, enc) || !ReferenceEquals(_room?.LocalParticipant, lp)) return false;
            var src = new EncodedVideoSource(enc.Width, enc.Height);
            var track = LocalVideoTrack.Create("screen", src);
            try
            {
                var pub = await lp.PublishTrackAsync(track, EncodedPublishOptions(enc.Width, enc.Height, enc.Fps)).ConfigureAwait(false);
                if (!ReferenceEquals(_screenEncoded, enc)) { try { await lp.UnpublishTrackAsync(pub.Sid).ConfigureAwait(false); } catch { } try { src.Dispose(); } catch { } return false; }
                enc.Swap(src);
                _screenTrack = track; _screenSid = pub.Sid;
            }
            catch { try { src.Dispose(); } catch { } return false; }
            Raise();
            _ = VerifyEncodedCodec(enc);
            return true;
        }
        finally { _republishGate.Release(); }
    }

    readonly SemaphoreSlim _republishGate = new(1, 1);
    long _connectedAt;

    /// <summary>
    /// 6.10.1: zaraz po publikacji — jaki kodek naprawdę wynegocjowano. W CI ścieżka gotowego H.264 opublikowana tuż po wejściu do rozmowy
    /// dostała raz VP8 (każda ramka odrzucona, widzowie bez obrazu). Inny niż H.264 → publikacja od nowa (najwyżej 2 razy), zanim widzowie zauważą.
    /// </summary>
    async Task VerifyEncodedCodec(EncodedScreen enc)
    {
        try
        {
            var gen = enc.Republished;
            string? codec = null;
            var end = Environment.TickCount64 + 4000;
            while (Environment.TickCount64 < end && ReferenceEquals(_screenEncoded, enc) && enc.Republished == gen)
            {
                var st = await ScreenStats().ConfigureAwait(false);
                if ((st is null ? null : StreamProbe.Read(st, true))?.Codec is { } c) { codec = c; break; }
                await Task.Delay(200).ConfigureAwait(false);
            }
            if (codec is null || codec == "h264" || !ReferenceEquals(_screenEncoded, enc) || enc.Republished != gen || gen >= 2) return;
            try { Note?.Invoke($"Transmisja: ścieżka gotowego H.264 wynegocjowana jako {codec} — publikacja od nowa"); } catch { }
            await RepublishEncodedScreen().ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>Ta ramka gotowego H.264 należy jeszcze do bieżącej transmisji (nie po zatrzymaniu, rozłączeniu ani przejściu na procesor).</summary>
    internal bool IsCurrent(EncodedScreen e) => ReferenceEquals(_screenEncoded, e);

    /// <summary>
    /// 6.10: koder karty zawiódł w trakcie (reset sterownika, przełączenie karty, strażnik) — ta sama transmisja
    /// idzie dalej procesorem: nowa ścieżka obrazu (dzisiejsza droga, OpenH264), dźwięk ekranu zostaje. Zwraca funkcję na klatki BGRA.
    /// </summary>
    public async Task<Action<byte[], int, int>?> ScreenToCpu(int width, int height, int fps)
    {
        if (_room?.LocalParticipant is not { } lp) return null;
        var sid = _screenSid; var enc = _screenEncoded; var src = _screenSrc;
        _screenEncoded = null; _screenSrc = null; _screenTrack = null; _screenSid = null;
        enc?.Close();
        if (sid is not null) { try { await lp.UnpublishTrackAsync(sid).ConfigureAwait(false); } catch { } }
        try { src?.Dispose(); } catch { }
        await PublishCpuScreen(lp, width, height, fps).ConfigureAwait(false);
        Raise();
        return CpuScreenPush();
    }

    async Task PublishCpuScreen(LocalParticipant lp, int width, int height, int fps)
    {
        var src = new VideoSource(width, height, isScreencast: true);
        var track = LocalVideoTrack.Create("screen", src);
        // 6.9.2: BEZ simulcastu — biblioteka LiveKit dla .NET (0.1.8) koduje obraz tylko procesorem (OpenH264, bez NVENC/AMF/Media Foundation),
        // a dwie warstwy naraz (np. 1080p + 720p w 60 kl/s) zatykały komputer nadającego („tnie cały komp”), przez co obraz tnął się też u oglądających.
        // Jedna warstwa = połowa pracy. 6.10: kartą graficzną koduje okno (StartEncodedScreenShare); ta droga zostaje jako zapas.
        try
        {
            var pub = await lp.PublishTrackAsync(track, new TrackPublishOptions
            {
                Source = TrackSource.SourceScreenshare, Simulcast = false, VideoCodec = VideoCodec.H264,
                VideoEncoding = new VideoEncodingOptions { MaxBitrate = ScreenBitrate(width, height, fps), MaxFramerate = (uint)fps },
            }).ConfigureAwait(false);
            _screenSrc = src; _screenTrack = track; _screenSid = pub.Sid;
        }
        catch { try { src.Dispose(); } catch { } throw; }
        ScreenFps = fps; ScreenHeight = height;
    }

    Action<byte[], int, int> CpuScreenPush() => (bgra, w, h) =>
    {
        var s = _screenSrc;
        if (s is null) return;
        try { s.CaptureFrame(new VideoFrame(w, h, VideoBufferType.Bgra, bgra)); } catch { }
    };

    async Task PublishScreenAudio(LocalParticipant lp)
    {
        try
        {
            _screenAudioSrc = new AudioSource(Rate, 2, 200);
            _screenAudioTrack = LocalAudioTrack.Create("screen-audio", _screenAudioSrc);
            var ap = await lp.PublishTrackAsync(_screenAudioTrack, new TrackPublishOptions
            {
                Source = TrackSource.SourceScreenshareAudio, Dtx = false, Red = false,
                AudioEncoding = new AudioEncodingOptions { MaxBitrate = 128_000 },
            }).ConfigureAwait(false);
            _screenAudioSid = ap.Sid;
        }
        catch { _screenAudioSrc = null; _screenAudioTrack = null; }
    }

    /// <summary>Dźwięk z ekranu (stereo przeplatane, 48 kHz, 10 ms = 960 próbek).</summary>
    public void PushScreenAudio(short[] interleavedStereo10ms)
    {
        var s = _screenAudioSrc;
        if (s is null) return;
        try { s.CaptureFrame(new AudioFrame(interleavedStereo10ms, Rate, 2, interleavedStereo10ms.Length / 2)); } catch { }
    }

    public bool ScreenAudio => _screenAudioTrack is not null;

    // ───────────────────────── kamera ─────────────────────────

    /// <summary>
    /// Włącza kamerę w rozmowie: zwraca funkcję, do której okno podaje klatki BGRA.
    /// 6.9: zwykle 1280×720, 30 kl/s, do 1,7 Mb/s z simulcastem (słabsi widzowie dostają mniejszą warstwę); <paramref name="low"/> = jak przed 6.9
    /// (640×360, 24 kl/s, 600 kb/s, bez simulcastu) — gdy serwer ma zajęte łącze (kanał z maxCamera „360p”).
    /// </summary>
    public async Task<Action<byte[], int, int>?> StartCamera(int width, int height, bool low = false)
    {
        var room = _room;
        if (room?.LocalParticipant is not { } lp) return null;
        await StopCamera().ConfigureAwait(false);
        var src = new VideoSource(width, height, isScreencast: false);
        var track = LocalVideoTrack.Create("camera", src);
        var pub = await lp.PublishTrackAsync(track, new TrackPublishOptions
        {
            Source = TrackSource.SourceCamera, Simulcast = !low,
            VideoEncoding = low ? new VideoEncodingOptions { MaxBitrate = 600_000, MaxFramerate = 24 } : new VideoEncodingOptions { MaxBitrate = CameraHdBitrate, MaxFramerate = 30 },
        }).ConfigureAwait(false);
        _camSrc = src; _camTrack = track; _camSid = pub.Sid;
        Raise();
        return (bgra, w, h) =>
        {
            var s = _camSrc;
            if (s is null) return;
            try { s.CaptureFrame(new VideoFrame(w, h, VideoBufferType.Bgra, bgra)); } catch { }
        };
    }

    public async Task StopCamera()
    {
        var lp = _room?.LocalParticipant;
        var sid = _camSid; var src = _camSrc;
        _camSrc = null; _camTrack = null; _camSid = null;
        if (lp is not null && sid is not null) { try { await lp.UnpublishTrackAsync(sid).ConfigureAwait(false); } catch { } }
        try { src?.Dispose(); } catch { }
        Raise();
    }

    public async Task StopScreenShare()
    {
        var lp = _room?.LocalParticipant;
        var sid = _screenSid; var asid = _screenAudioSid;
        var src = _screenSrc; var asrc = _screenAudioSrc; var enc = _screenEncoded;
        _screenSrc = null; _screenEncoded = null; _screenTrack = null; _screenSid = null;
        _screenAudioSrc = null; _screenAudioTrack = null; _screenAudioSid = null;
        if (lp is not null)
        {
            if (sid is not null) { try { await lp.UnpublishTrackAsync(sid).ConfigureAwait(false); } catch { } }
            if (asid is not null) { try { await lp.UnpublishTrackAsync(asid).ConfigureAwait(false); } catch { } }
        }
        enc?.Close();
        try { src?.Dispose(); } catch { }
        try { asrc?.Dispose(); } catch { }
        Raise();
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        try { _apm?.Dispose(); } catch { }
        _apm = null;
        try { _rnn?.Dispose(); } catch { } // Process po Dispose nic nie robi (blokada w Rnnoise) — mikrofon może jeszcze chwilę podawać próbki
        _rnn = null;
    }

    // ───────────────────────── dźwięk jednej osoby ─────────────────────────

    sealed class RemoteAudio(long uid, bool screen, VoiceEngine owner) : IDisposable
    {
        readonly CancellationTokenSource _cts = new();
        public long UserId { get; } = uid;
        public bool Screen { get; } = screen;
        public SampleRing Ring { get; } = new(Rate * (screen ? 2 : 1) / 2);
        /// <summary>6.4: kiedy zasubskrybowano (bramka odszyfrowania) i ile ramek odrzucono, zanim się otworzyła.</summary>
        public long SubscribedAt { get; } = Environment.TickCount64;
        public int Dropped;

        public void Start(Track track)
        {
            var ct = _cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var stream = new AudioStream(track, (uint)Rate, 1u);
                    var open = false;
                    await foreach (var ev in stream.WithCancellation(ct).ConfigureAwait(false))
                    {
                        // szyfrowana rozmowa: nic do głośników, dopóki LiveKit nie potwierdzi odszyfrowania (bez szumu z zaszyfrowanych ramek)
                        if (!open && !(open = owner.Decrypted(UserId, SubscribedAt))) { Dropped++; continue; }
                        var f = ev.Frame;
                        Ring.Write(f.Data);
                        if (!Screen) owner.Heard(UserId, Pcm.Db(f.Data));
                    }
                }
                catch { }
            }, ct);
        }

        public void Dispose() { try { _cts.Cancel(); } catch { } Ring.Clear(); }
    }
}
