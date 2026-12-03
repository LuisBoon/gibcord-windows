using System.Runtime.InteropServices;
using GibCord.Core;
using GibCord.Core.Voice;
using Microsoft.UI.Dispatching;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using Role = NAudio.CoreAudioApi.Role;

namespace GibCord.App;

public sealed record AudioDevice(string Id, string Name);

/// <summary>
/// 6.4.2: wątki mikrofonu i głośników rozmowy dostają od Windowsa pierwszeństwo jak programy do muzyki (MMCSS „Pro Audio”) —
/// gra, która zajmuje cały procesor, nie rwie głosu. Raz na wątek (NAudio tworzy nowe wątki przy każdym włączeniu dźwięku).
/// </summary>
static class Mmcss
{
    [ThreadStatic] static bool _done;
    static bool _logged;

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);

    public static void Here()
    {
        if (_done) return;
        _done = true;
        try
        {
            uint i = 0;
            if (AvSetMmThreadCharacteristicsW("Pro Audio", ref i) == IntPtr.Zero && !_logged) { _logged = true; App.Log("Dźwięk: MMCSS niedostępne (" + Marshal.GetLastWin32Error() + ")"); }
        }
        catch { }
    }
}

/// <summary>Lista mikrofonów i głośników z Windowsa (WASAPI).</summary>
public static class AudioDevices
{
    public static List<AudioDevice> Inputs() => List(DataFlow.Capture);
    public static List<AudioDevice> Outputs() => List(DataFlow.Render);

    static List<AudioDevice> List(DataFlow flow)
    {
        var list = new List<AudioDevice> { new("", flow == DataFlow.Capture ? "Domyślny mikrofon Windows" : "Domyślne głośniki Windows") };
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
                try { list.Add(new(d.ID, d.FriendlyName)); } catch { }
        }
        catch (Exception ex) { App.Log("Lista urządzeń dźwięku: " + ex.Message); }
        return list;
    }

    public static MMDevice? Get(string id, DataFlow flow)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            if (!string.IsNullOrEmpty(id)) { try { return en.GetDevice(id); } catch { } }
            return en.GetDefaultAudioEndpoint(flow, flow == DataFlow.Capture ? Role.Communications : Role.Multimedia);
        }
        catch { return null; }
    }
}

/// <summary>
/// Mikrofon i głośniki podczas rozmowy: WASAPI (tryb współdzielony) ↔ <see cref="VoiceEngine"/> (48 kHz mono).
/// Mikrofon jest otwarty tylko w rozmowie albo podczas testu w ustawieniach — Windows pokazuje wtedy ikonkę mikrofonu.
/// </summary>
public sealed class AudioIo : IDisposable
{
    readonly VoiceEngine _v;
    WasapiCapture? _cap;
    WasapiOut? _out;
    WdlResampler? _rs;
    int _inRate;
    float[] _mono = [], _res = [];

    public string? Error { get; private set; }
    public bool Capturing => _cap is not null;
    public bool Playing => _out is not null;

    static readonly Guid IeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    public AudioIo(VoiceEngine v) { _v = v; }

    /// <summary>Urządzenie przestało działać (wyjęte słuchawki, zmiana profilu Bluetooth) — VoiceHost uruchamia dźwięk ponownie.</summary>
    public event Action? Lost;

    public void Start(string inputId, string outputId, bool output = true)
    {
        Stop();
        Error = null;
        try { StartCapture(inputId); }
        catch (Exception ex) { Error = "Nie udało się włączyć mikrofonu: " + ex.Message; App.Log(Error); StopCapture(); }
        if (!output) return;
        try { StartOutput(outputId); }
        catch (Exception ex) { Error ??= "Nie udało się włączyć głośników: " + ex.Message; App.Log("Głośniki: " + ex); StopOutput(); }
    }

    void StartCapture(string inputId)
    {
        var dev = AudioDevices.Get(inputId, DataFlow.Capture) ?? throw new InvalidOperationException("brak mikrofonu");
        var cap = new WasapiCapture(dev, true, 20);
        var fmt = cap.WaveFormat;
        _inRate = fmt.SampleRate;
        _rs = null;
        if (_inRate != VoiceEngine.Rate)
        {
            _rs = new WdlResampler();
            _rs.SetMode(true, 2, false);
            _rs.SetFilterParms();
            _rs.SetFeedMode(true);
            _rs.SetRates(_inRate, VoiceEngine.Rate);
        }
        cap.DataAvailable += (_, e) => OnMic(e.Buffer, e.BytesRecorded, fmt);
        cap.RecordingStopped += (_, e) =>
        {
            if (e.Exception is null) return;
            Error = "Mikrofon przestał działać: " + e.Exception.Message;
            App.Log(Error);
            if (ReferenceEquals(_cap, cap)) { _cap = null; try { cap.Dispose(); } catch { } Lost?.Invoke(); }
        };
        cap.StartRecording();
        _cap = cap;
    }

    void OnMic(byte[] buf, int bytes, WaveFormat fmt)
    {
        Mmcss.Here();
        var ch = Math.Max(1, fmt.Channels);
        int frames;
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt is WaveFormatExtensible x && x.SubFormat == IeeeFloat))
        {
            var f = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, bytes - bytes % (4 * ch)));
            frames = f.Length / ch;
            Ensure(ref _mono, frames);
            for (var i = 0; i < frames; i++) { float s = 0; for (var c = 0; c < ch; c++) s += f[i * ch + c]; _mono[i] = s / ch; }
        }
        else if (fmt.BitsPerSample == 16)
        {
            var s16 = MemoryMarshal.Cast<byte, short>(buf.AsSpan(0, bytes - bytes % (2 * ch)));
            frames = s16.Length / ch;
            Ensure(ref _mono, frames);
            for (var i = 0; i < frames; i++) { float s = 0; for (var c = 0; c < ch; c++) s += s16[i * ch + c] / 32768f; _mono[i] = s / ch; }
        }
        else if (fmt.BitsPerSample == 24)
        {
            var step = 3 * ch;
            frames = bytes / step;
            Ensure(ref _mono, frames);
            for (var i = 0; i < frames; i++)
            {
                float s = 0;
                for (var c = 0; c < ch; c++) { var o = i * step + c * 3; s += ((buf[o] << 8 | buf[o + 1] << 16 | buf[o + 2] << 24) >> 8) / 8388608f; }
                _mono[i] = s / ch;
            }
        }
        else if (fmt.BitsPerSample == 32)
        {
            var s32 = MemoryMarshal.Cast<byte, int>(buf.AsSpan(0, bytes - bytes % (4 * ch)));
            frames = s32.Length / ch;
            Ensure(ref _mono, frames);
            for (var i = 0; i < frames; i++) { float s = 0; for (var c = 0; c < ch; c++) s += s32[i * ch + c] / 2147483648f; _mono[i] = s / ch; }
        }
        else return;
        if (frames == 0) return;
        if (_rs is null) { _v.PushMic(_mono.AsSpan(0, frames)); return; }
        var outMax = (int)((long)frames * VoiceEngine.Rate / _inRate) + 32;
        Ensure(ref _res, outMax);
        var want = _rs.ResamplePrepare(frames, 1, out var inBuf, out var inOff);
        Array.Copy(_mono, 0, inBuf, inOff, Math.Min(want, frames));
        var got = _rs.ResampleOut(_res, 0, frames, outMax, 1);
        if (got > 0) _v.PushMic(_res.AsSpan(0, got));
    }

    static void Ensure(ref float[] a, int n) { if (a.Length < n) a = new float[Math.Max(n, 4096)]; }

    void StartOutput(string outputId)
    {
        var dev = AudioDevices.Get(outputId, DataFlow.Render) ?? throw new InvalidOperationException("brak głośników");
        var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 40);
        o.Init(new EngineOutput(_v));
        o.PlaybackStopped += (_, e) =>
        {
            if (e.Exception is null) return;
            Error = "Głośniki przestały działać: " + e.Exception.Message;
            App.Log(Error);
            if (ReferenceEquals(_out, o)) { _out = null; try { o.Dispose(); } catch { } Lost?.Invoke(); }
        };
        o.Play();
        _out = o;
    }

    void StopCapture() { var c = _cap; _cap = null; try { c?.StopRecording(); } catch { } try { c?.Dispose(); } catch { } }
    void StopOutput() { var o = _out; _out = null; try { o?.Stop(); } catch { } try { o?.Dispose(); } catch { } }

    public void Stop() { StopCapture(); StopOutput(); }
    public void Dispose() => Stop();

    /// <summary>Zmiksowany dźwięk rozmowy: 48 kHz stereo (mono powielone na dwa kanały).</summary>
    sealed class EngineOutput(VoiceEngine v) : ISampleProvider
    {
        float[] _m = new float[4800];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(VoiceEngine.Rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            Mmcss.Here();
            var frames = count / 2;
            if (_m.Length < frames) _m = new float[frames];
            try { v.ReadOutput(_m.AsSpan(0, frames)); } catch { Array.Clear(_m, 0, frames); }
            for (var i = 0; i < frames; i++) { buffer[offset + 2 * i] = _m[i]; buffer[offset + 2 * i + 1] = _m[i]; }
            return frames * 2;
        }
    }
}

/// <summary>Krótkie dźwięki rozmów (wejście, wyjście, wyciszenie, dzwonek) — miękkie sinusy jak „Miękkie” na stronie.</summary>
/// <summary>Dźwięki z soundboardu (MP3 z serwera) — na wybranych głośnikach, z głośnością dźwięku × głośność rozmowy.</summary>
public static class Sfx
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    static readonly Dictionary<string, byte[]> Cache = [];
    static int _playing;

    /// <summary>6.9.1: ucięcie po <c>maxMs</c> z krótkim ściszeniem na końcu (dźwięk wejścia).</summary>
    sealed class Cut(ISampleProvider src, int maxMs) : ISampleProvider
    {
        long _pos;
        public WaveFormat WaveFormat => src.WaveFormat;
        public int Read(float[] buffer, int offset, int count)
        {
            var n = src.Read(buffer, offset, count);
            double perMs = WaveFormat.SampleRate * WaveFormat.Channels / 1000.0;
            if ((_pos + n) / perMs > maxMs - GibCord.Core.EntranceRules.FadeMs)
                for (var i = 0; i < n; i++)
                {
                    var ms = (_pos + i) / perMs;
                    if (ms >= maxMs) { n = i; break; }
                    buffer[offset + i] *= (float)GibCord.Core.EntranceRules.Gain(ms, maxMs);
                }
            _pos += n;
            return n;
        }
    }

    /// <param name="maxMs">0 = cały dźwięk (soundboard).</param>
    public static async void Play(Uri? url, double volume, string deviceId, int maxMs = 0, CancellationToken stop = default)
    {
        if (url is null || Options.Demo || volume <= 0) return;
        if (Interlocked.Increment(ref _playing) > 4) { Interlocked.Decrement(ref _playing); return; } // naraz najwyżej 4
        try
        {
            byte[]? data;
            lock (Cache) Cache.TryGetValue(url.AbsoluteUri, out data);
            if (data is null)
            {
                data = await Http.GetByteArrayAsync(url);
                if (data.Length < 2_000_000) lock (Cache) { if (Cache.Count > 60) Cache.Clear(); Cache[url.AbsoluteUri] = data; }
            }
            var bytes = data;
            await Task.Run(() =>
            {
                using var ms = new MemoryStream(bytes);
                using var reader = new StreamMediaFoundationReader(ms);
                var vol = new NAudio.Wave.SampleProviders.VolumeSampleProvider(maxMs > 0 ? new Cut(reader.ToSampleProvider(), maxMs) : reader.ToSampleProvider()) { Volume = (float)Math.Clamp(volume, 0, 2) };
                var dev = AudioDevices.Get(deviceId, DataFlow.Render);
                using var o = dev is null ? new WasapiOut(AudioClientShareMode.Shared, 80) : new WasapiOut(dev, AudioClientShareMode.Shared, true, 80);
                o.Init(vol);
                o.Play();
                var end = Environment.TickCount64 + 15000;
                while (o.PlaybackState == PlaybackState.Playing && Environment.TickCount64 < end && !stop.IsCancellationRequested) Thread.Sleep(30);
            });
        }
        catch (Exception ex) { App.Log("Soundboard: " + ex.Message); }
        finally { Interlocked.Decrement(ref _playing); }
    }
}

public static class Tones
{
    static WasapiOut? _ring;

    public static void Play(string kind)
    {
        if (Options.Demo || (kind == "msg" ? !App.Prefs.MessageSound : !App.Prefs.Sounds)) return;
        var winter = Ui.Winter.Active; // 6.1: zimą dzwoneczki (te same chwile, inna barwa i wyższe nuty)
        (double f, double ms)[] notes = winter ? kind switch
        {
            "join" => [(1046.5, 110), (1567.98, 220)],
            "leave" => [(1318.51, 110), (880, 220)],
            "joinOther" => [(1174.66, 180)],
            "leaveOther" => [(783.99, 180)],
            "mute" => [(880, 110)],
            "unmute" => [(1318.51, 110)],
            "msg" => [(1567.98, 70), (2093, 90), (2637.02, 200)],
            _ => [(1200, 140)],
        } : kind switch
        {
            "join" => [(523.25, 90), (783.99, 140)],
            "leave" => [(659.25, 90), (440, 150)],
            "joinOther" => [(587.33, 110)],
            "leaveOther" => [(392, 120)],
            "mute" => [(440, 70)],
            "unmute" => [(660, 70)],
            "msg" => [(880, 60), (1174.66, 90)],
            "clip" => [(783.99, 60), (1046.5, 60), (1567.98, 120)], // 6.2: klip zapisany
            _ => [(600, 80)],
        };
        _ = Task.Run(() =>
        {
            try
            {
                using var o = new WasapiOut(AudioClientShareMode.Shared, 60);
                o.Init(new Notes(notes, winter ? 0.2f : 0.18f, bell: winter));
                o.Play();
                while (o.PlaybackState == PlaybackState.Playing) Thread.Sleep(20);
            }
            catch { }
        });
    }

    /// <summary>Dzwonek przychodzącej rozmowy — gra w kółko, aż <see cref="StopRing"/>.</summary>
    public static void StartRing()
    {
        if (Options.Demo || _ring is not null) return;
        try
        {
            var o = new WasapiOut(AudioClientShareMode.Shared, 60);
            // 6.1: zimą dzwonek gra „Jingle Bells” (E E E, E E E, E G C D E)
            o.Init(Ui.Winter.Active
                ? new Notes([(659.25, 170), (0, 40), (659.25, 170), (0, 40), (659.25, 340), (0, 80), (659.25, 170), (0, 40), (659.25, 170), (0, 40), (659.25, 340), (0, 80),
                    (659.25, 170), (0, 40), (783.99, 170), (0, 40), (523.25, 250), (0, 30), (587.33, 110), (0, 30), (659.25, 460), (0, 1300)], 0.17f, loop: true, bell: true)
                : new Notes([(659.25, 160), (0, 40), (830.61, 160), (0, 40), (987.77, 220), (0, 1200)], 0.16f, loop: true));
            o.Play();
            _ring = o;
        }
        catch { }
    }

    public static void StopRing()
    {
        var o = _ring; _ring = null;
        try { o?.Stop(); o?.Dispose(); } catch { }
    }

    sealed class Notes((double f, double ms)[] notes, float vol, bool loop = false, bool bell = false) : ISampleProvider
    {
        int _i, _pos;
        double _phase;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var n = 0;
            while (n < count)
            {
                if (_i >= notes.Length) { if (!loop) break; _i = 0; }
                var (f, ms) = notes[_i];
                var len = (int)(48000 * ms / 1000);
                var t = _pos / (double)len;
                var env = Math.Min(1, Math.Min(t * 12, (1 - t) * 6)); // szybki atak, łagodne wygaszenie
                double smp;
                if (bell)
                {
                    // dzwoneczek: uderzenie i wybrzmiewanie, do tego nieharmoniczne alikwoty (jak metal)
                    env = Math.Min(1, t * 60) * Math.Exp(-t * 4.2) * Math.Min(1, (1 - t) * 20);
                    smp = (Math.Sin(_phase) + .45 * Math.Sin(_phase * 2.756) + .2 * Math.Sin(_phase * 5.404)) / 1.65;
                }
                else smp = Math.Sin(_phase);
                buffer[offset + n++] = f <= 0 ? 0 : (float)(smp * env * vol);
                _phase += 2 * Math.PI * f / 48000;
                if (++_pos >= len) { _pos = 0; _i++; _phase = 0; }
            }
            return n;
        }
    }
}

/// <summary>
/// Spina rozmowę z Windowsem: mikrofon/głośniki tylko w rozmowie, „naciśnij, aby mówić” (klawisz działa też w grze),
/// dźwięki wejścia/wyjścia osób i dzwonek.
/// </summary>
public sealed class VoiceHost
{
    readonly GibCordClient _c;
    readonly AudioIo _io;
    int _pttGen;
    bool _pttOn;
    long _room;
    HashSet<long> _members = [];
    string _devIn = "", _devOut = "";
    bool _testing;

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

    readonly ScreenShare? _screen;
    readonly Camera? _cam;
    readonly DispatcherQueueTimer _restart;
    DeviceWatch? _devWatch;
    MMDeviceEnumerator? _devEnum;

    /// <summary>Zmiana domyślnego mikrofonu / głośników w Windows (np. podłączone słuchawki).</summary>
    sealed class DeviceWatch(Action changed) : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { if (role == Role.Communications || role == Role.Multimedia) changed(); }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    public VoiceHost(GibCordClient c, DispatcherQueue dq, ScreenShare? screen = null, Camera? cam = null)
    {
        _c = c;
        _screen = screen;
        _cam = cam;
        _io = new AudioIo(c.Voice);
        // urządzenie zniknęło albo zmieniło się domyślne → po chwili włączamy dźwięk od nowa (inaczej cisza do końca rozmowy)
        _restart = dq.CreateTimer();
        _restart.Interval = TimeSpan.FromMilliseconds(1500);
        _restart.IsRepeating = false;
        _restart.Tick += (_, _) => { if (_c.VoiceChannelId != 0) { var o = _c.Voice.Options; _devIn = o.InputDevice; _devOut = o.OutputDevice; _io.Start(o.InputDevice, o.OutputDevice); } };
        _io.Lost += () => dq.TryEnqueue(() => { _restart.Stop(); _restart.Start(); });
        try
        {
            _devWatch = new DeviceWatch(() => dq.TryEnqueue(() =>
            {
                var o = _c.Voice.Options;
                if (_c.VoiceChannelId != 0 && (o.InputDevice == "" || o.OutputDevice == "")) { _restart.Stop(); _restart.Start(); }
            }));
            _devEnum = new MMDeviceEnumerator();
            _devEnum.RegisterEndpointNotificationCallback(_devWatch);
        }
        catch (Exception ex) { App.Log("Obserwowanie urządzeń dźwięku: " + ex.Message); }
        c.VoiceChanged += Sync;
        c.Store.Changed += ch => { if (ch.Kind is ChangeKind.Voice or ChangeKind.All) MembersChanged(); };
        c.SoundPlayed += s => Sfx.Play(c.Api.Abs(s.Url), s.Volume * c.Voice.Options.OutputVolume, c.Voice.Options.OutputDevice);
        c.EntrancePlayed += s => Sfx.Play(c.Api.Abs(s.Url), s.Volume * c.Voice.Options.OutputVolume, c.Voice.Options.OutputDevice, s.MaxMs); // 6.9.1: głośność jak soundboard
    }

    public string? AudioError => _io.Error;

    /// <summary>Po zmianie urządzeń w ustawieniach.</summary>
    public void Restart()
    {
        if (!_io.Capturing && !_io.Playing) return;
        var o = _c.Voice.Options;
        _devIn = o.InputDevice; _devOut = o.OutputDevice;
        _io.Start(o.InputDevice, o.OutputDevice, output: !_testing || _c.VoiceChannelId != 0);
    }

    /// <summary>Test mikrofonu w ustawieniach (bez rozmowy): sam mikrofon, poziom w <see cref="VoiceEngine.MicDb"/>.</summary>
    public void SetTesting(bool on)
    {
        _testing = on;
        if (_c.VoiceChannelId != 0) return;
        if (on) _io.Start(_c.Voice.Options.InputDevice, "", output: false);
        else _io.Stop();
    }

    /// <summary>
    /// „Naciśnij, aby mówić”: klawisz sprawdzany na osobnym wątku (6.4.2) — wcześniej co 15 ms na wątku okna przez całą rozmowę,
    /// także bez tego trybu. Teraz: co 15 ms tylko w trybie PTT, inaczej co 250 ms (czy tryb się nie zmienił); gra obciążająca
    /// procesor nie opóźnia klawisza, bo wątek ma wyższy priorytet niż okno.
    /// </summary>
    void PttStart()
    {
        if (_pttOn) return;
        _pttOn = true;
        var gen = Interlocked.Increment(ref _pttGen);
        new Thread(() => PttLoop(gen)) { IsBackground = true, Name = "GibCord PTT", Priority = ThreadPriority.AboveNormal }.Start();
    }

    void PttStop()
    {
        if (!_pttOn) return;
        _pttOn = false;
        Interlocked.Increment(ref _pttGen);
        _c.Voice.PttDown = false;
    }

    void PttLoop(int gen)
    {
        while (Volatile.Read(ref _pttGen) == gen)
        {
            var o = _c.Voice.Options;
            var ptt = o.Mode == "ptt" && o.PttKey > 0;
            var down = ptt && (GetAsyncKeyState(o.PttKey) & 0x8000) != 0;
            if (Volatile.Read(ref _pttGen) != gen) break;
            _c.Voice.PttDown = down;
            Thread.Sleep(ptt ? 15 : 250);
        }
    }

    void Sync()
    {
        var inCall = _c.VoiceChannelId != 0 && !_c.Offline;
        var o = _c.Voice.Options;
        if (inCall && (!_io.Capturing || !_io.Playing || _devIn != o.InputDevice || _devOut != o.OutputDevice))
        {
            _devIn = o.InputDevice; _devOut = o.OutputDevice;
            _io.Start(o.InputDevice, o.OutputDevice);
        }
        else if (!inCall && (_io.Capturing || _io.Playing) && !_testing) _io.Stop();
        if (inCall) PttStart(); else PttStop();
        if (!inCall && _screen?.Active == true) _screen.Stop(silent: true);
        // rozmowa sama zakończyła transmisję (zmiana kanału, błąd, odebrane uprawnienie) — zgaś też przechwytywanie (żółta ramka)
        else if (_screen?.Active == true && !_c.Voice.ScreenSharing && Environment.TickCount64 - _screen.StartedAt > 5000) _screen.Stop(silent: true);
        if (!inCall && _cam?.Active == true) _cam.Stop();
        // głos się zerwał i połączył ponownie — kamera nie jest już publikowana: publikujemy ją od nowa
        else if (_cam?.Active == true && !_c.Voice.CameraOn && _c.Voice.State == VoiceState.Connected && Environment.TickCount64 - _cam.StartedAt > 5000) _ = _cam.Republish();
        if (_c.VoiceChannelId != _room)
        {
            if (_room == 0 && _c.VoiceChannelId != 0) Tones.Play("join");
            else if (_room != 0 && _c.VoiceChannelId == 0) Tones.Play("leave");
            _room = _c.VoiceChannelId;
            _members = Members();
        }
    }

    HashSet<long> Members() => [.. (_c.Store.Voice.GetValueOrDefault(_room) ?? []).Select(m => m.UserId)];

    void MembersChanged()
    {
        if (_room == 0) return;
        var now = Members();
        var me = _c.Store.Me.Id;
        if (now.Except(_members).Any(u => u != me)) Tones.Play("joinOther");
        else if (_members.Except(now).Any(u => u != me)) Tones.Play("leaveOther");
        _members = now;
    }
}
