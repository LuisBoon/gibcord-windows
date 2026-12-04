using GibCord.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Media.Core;
using Windows.Media.Playback;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using VirtualKey = Windows.System.VirtualKey;

namespace GibCord.App.Ui;

/// <summary>
/// 6.10: film w czacie z własnymi przyciskami (wariant A z makiety „Odtwarzacz filmów w czacie”).
/// MediaPlayerElement tylko dekoduje i rysuje obraz (bez przycisków Windows, które w wąskim filmie pionowym wychodziły poza kadr).
/// Na filmie: duży ▶ na środku, gdy film nie gra, i ciemny pasek na dole: ▶/❚❚ w gradiencie akcentu, postęp z uchwytem do przeciągania,
/// czas, głośność, pełny ekran. W wąskim filmie pasek chowa najpierw głośność, potem długość filmu (▶, postęp i pełny ekran zostają).
/// Czas odświeża jeden licznik na film i tylko w trakcie grania — filmy stojące w długim czacie nic nie liczą.
/// </summary>
sealed class VideoView : UserControl
{
    readonly Attachment _a;
    readonly Uri _src;
    /// <summary>Adres z serwera i klatka podglądu — dla dawnego odtwarzacza, gdy administrator wyłączy nowy (6.10.2).</summary>
    readonly Uri _url;
    readonly Uri? _posterUri;
    bool _legacy;
    readonly DispatcherQueue _dq;
    readonly MediaPlayer _mp;
    readonly MediaPlayerElement _el;
    /// <summary>Miejsce filmu w czacie — na pełnym ekranie zostaje puste (z tym samym rozmiarem, czat nie skacze).</summary>
    readonly Grid _slot = new();
    /// <summary>Obraz i przyciski — przy pełnym ekranie przenoszone w całości na warstwę nad oknem.</summary>
    readonly Grid _stage = new() { Background = Theme.Transparent };
    readonly Image? _poster;
    readonly Border _big;
    readonly Viewbox _bigIco;
    readonly Border _bar;
    readonly Button _playBtn, _volBtn, _fullBtn;
    readonly Viewbox _playIco, _pauseIco;
    readonly Grid _track;
    readonly Border _rail, _fill;
    readonly Ellipse _thumb;
    readonly TranslateTransform _thumbX = new();
    readonly TextBlock _time;
    /// <summary>Ikony głośności i pełnego ekranu rysowane jak na makiecie (głośnik, cztery narożniki) — tak samo w Windows 10 i 11.</summary>
    readonly Viewbox _volOn, _volOff, _fullOn, _fullOff;
    readonly double _w;
    Stream? _posterData;
    Border? _error;
    DispatcherQueueTimer? _tick;
    UserControl? _host;
    Flyout? _volFly;
    /// <summary>Czy film ma grać (po kliknięciu ▶, zanim Windows zgłosi „gra”) — od tego zależy ▶/❚❚.</summary>
    bool _want;
    bool _started, _dragging, _isFull, _loaded, _barShown = true, _syncing, _failed;
    bool? _shownPlaying;
    /// <summary>2: „0:05 / 0:13”, 1: „0:05”, 0: bez czasu (bardzo wąski film).</summary>
    int _timeMode = 2;
    double _dragAt, _barW;
    long _lastSeek, _lastMove, _playAt;

    /// <summary>Głośność wspólna dla filmów w czacie (zmiana w jednym działa przy następnych).</summary>
    static double _volume = 1;
    static bool _muted;
    static TextBlock? _meas;

    public VideoView(Uri url, Attachment a, Uri? poster)
    {
        _a = a;
        _url = url; _posterUri = poster;
        _dq = DispatcherQueue.GetForCurrentThread();
        double w0 = a.Width is > 0 ? a.Width.Value : 480, h0 = a.Height is > 0 ? a.Height.Value : 270;
        var k = Math.Min(1, Math.Min(440 / w0, 320 / h0));
        // pionowy 9:16 = 180×320 (bez dawnego poszerzania do 200 px — pasek sam się dopasuje)
        double w = Math.Max(160, Math.Round(w0 * k)), h = Math.Max(120, Math.Round(h0 * k));
        _w = w;
        var light = Theme.Light;
        var ink = light ? Theme.Fg : U.B("#e9e3f3");

        // ── obraz ──
        var demo = MediaViews.DemoFiles?.Invoke(a);
        _src = demo is { } d ? new Uri(d.Video) : url;
        _mp = new MediaPlayer { AutoPlay = false, Volume = _volume, IsMuted = _muted };
        try { _mp.Source = MediaSource.CreateFromUri(_src); }
        catch (Exception ex) { App.Log("Film: " + ex.Message); }
        _el = new MediaPlayerElement { AreTransportControlsEnabled = false, Stretch = Stretch.Uniform, IsHitTestVisible = false };
        _el.SetMediaPlayer(_mp);
        AutomationProperties.SetAccessibilityView(_el, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);

        // 6.6: klatka podglądu z serwera — do pierwszego włączenia (albo przewinięcia)
        ImageSource? ps = null;
        if (demo is { } dp && File.Exists(dp.Poster))
            try { _posterData = new MemoryStream(File.ReadAllBytes(dp.Poster)); var bi = new BitmapImage(); bi.SetSource(_posterData.AsRandomAccessStream()); ps = bi; } catch { }
        else if (poster is not null) ps = Images.Get(poster, (int)Math.Min(880, w * 2));
        if (ps is not null) _poster = new Image { Source = ps, Stretch = Stretch.Uniform, IsHitTestVisible = false };
        Brush bg = poster is null && Images.Blur(a.Preview, w / h) is { } blur ? new ImageBrush { ImageSource = blur, Stretch = Stretch.Fill } : U.B("#cc08040f");

        // ── duży ▶ na środku ──
        _bigIco = PlayShape(20, U.B("#ffffff"));
        _big = new Border
        {
            Width = 52, Height = 52, CornerRadius = new CornerRadius(26), Background = U.B("#B8140C22"), BorderBrush = U.WW(.35), BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Child = _bigIco,
        };

        // ── pasek ──
        _playIco = PlayShape(11, Theme.OnAccent);
        _pauseIco = PauseShape(11, Theme.OnAccent);
        _pauseIco.Visibility = Visibility.Collapsed;
        _playBtn = new Button
        {
            Content = new Grid().Add(_playIco, _pauseIco), Width = 24, Height = 24, Padding = U.Th(0), CornerRadius = new CornerRadius(12),
            Background = Theme.AccentGradient(), BorderThickness = U.Th(0), VerticalAlignment = VerticalAlignment.Center,
        };
        _playBtn.Resources["ButtonBackgroundPointerOver"] = Theme.AccentHover;
        _playBtn.Resources["ButtonBackgroundPressed"] = Theme.AccentPressed;
        _playBtn.Click += (_, _) => Toggle();
        Motion.Pressable(_playBtn, .88f);

        _rail = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = light ? U.W(.16) : U.WW(.2), VerticalAlignment = VerticalAlignment.Center };
        _fill = new Border { Height = 4, Width = 0, CornerRadius = new CornerRadius(2), Background = Theme.Accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        _thumb = new Ellipse
        {
            Width = 10, Height = 10, Fill = light ? Theme.Accent : U.B("#ffffff"), Stroke = light ? U.B("#ffffff") : null, StrokeThickness = light ? 1.5 : 0,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, RenderTransform = _thumbX,
        };
        _track = new Grid { Height = 22, Background = Theme.Transparent, VerticalAlignment = VerticalAlignment.Center, Margin = U.Th(7, 0, 0, 0) }.Add(_rail, _fill, _thumb);
        AutomationProperties.SetName(_track, "Postęp filmu");
        _track.SizeChanged += (_, _) => Paint();
        _track.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            if (!CanSeek()) return;
            _dragging = true;
            _track.CapturePointer(e.Pointer);
            SeekTo(At(e.GetCurrentPoint(_track).Position.X), false);
        };
        _track.PointerMoved += (_, e) => { if (!_dragging) return; e.Handled = true; SeekTo(At(e.GetCurrentPoint(_track).Position.X), false); };
        _track.PointerReleased += (_, e) =>
        {
            if (!_dragging) return;
            e.Handled = true;
            _dragging = false;
            _track.ReleasePointerCapture(e.Pointer);
            SeekTo(At(e.GetCurrentPoint(_track).Position.X), true);
        };
        _track.PointerCaptureLost += (_, _) => { if (!_dragging) return; _dragging = false; SeekTo(_dragAt, true); };
        _track.Tapped += (_, e) => e.Handled = true;

        _time = new TextBlock
        {
            FontSize = 11.5, FontFamily = Theme.Font, FontWeight = FontWeights.Medium, Foreground = ink, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap, Margin = U.Th(7, 0, 0, 0), IsHitTestVisible = false,
        };
        Typography.SetNumeralAlignment(_time, FontNumeralAlignment.Tabular);

        _volOn = Speaker(14, ink, muted: false);
        _volOff = Speaker(14, ink, muted: true);
        _volBtn = BarButton(new Grid().Add(_volOn, _volOff), "Głośność", ShowVolume, light);
        _fullOn = Strokes(14, ink, [new(4, 9), new(4, 4), new(9, 4)], [new(20, 9), new(20, 4), new(15, 4)], [new(4, 15), new(4, 20), new(9, 20)], [new(20, 15), new(20, 20), new(15, 20)]);
        _fullOff = Strokes(14, ink, [new(9, 4), new(9, 9), new(4, 9)], [new(15, 4), new(15, 9), new(20, 9)], [new(9, 20), new(9, 15), new(4, 15)], [new(15, 20), new(15, 15), new(20, 15)]);
        _fullOff.Visibility = Visibility.Collapsed;
        _fullBtn = BarButton(new Grid().Add(_fullOn, _fullOff), "Pełny ekran", ToggleFull, light);
        ShowVolIcon();

        var row = new Grid().Cols("auto", "*", "auto", "auto", "auto").Add(_playBtn.At(0, 0), _track.At(0, 1), _time.At(0, 2), _volBtn.At(0, 3), _fullBtn.At(0, 4));
        _bar = new Border
        {
            Height = 34, CornerRadius = new CornerRadius(12), Padding = U.Th(8, 0), Margin = U.Th(6), VerticalAlignment = VerticalAlignment.Bottom, Child = row,
            Background = light ? U.B("#E6" + Theme.P.Surface[1..]) : U.B("#C7100A1C"), BorderBrush = light ? U.W(.1) : null, BorderThickness = U.Th(light ? 1 : 0),
        };
        _bar.SizeChanged += (_, e) => { _barW = e.NewSize.Width; Fit(); };
        _bar.Tapped += (_, e) => e.Handled = true;       // klik obok przycisku nie zatrzymuje filmu
        _bar.DoubleTapped += (_, e) => e.Handled = true;
        if (Motion.On)
        {
            _big.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };
            _bar.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(220) };
            if (_poster is not null) _poster.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) };
        }

        // ── całość ──
        _stage.Add(_el, _poster);
        if (a.Processing) _stage.Add(Badge("Przygotowuję film do odtwarzania…"));
        _stage.Add(_big, _bar);
        _stage.Tapped += (_, e) => { e.Handled = true; FocusSelf(FocusState.Pointer); Toggle(); };
        _stage.DoubleTapped += (_, e) => { e.Handled = true; Toggle(); ToggleFull(); }; // drugie kliknięcie cofa pierwsze (jak na YouTube)
        _stage.PointerMoved += (_, _) => Wake();
        _slot.Children.Add(_stage);
        Content = new Border { Width = w, Height = h, CornerRadius = new CornerRadius(10), Background = bg, Child = _slot };

        HorizontalAlignment = HorizontalAlignment.Left;
        Margin = U.Th(0, 3, 0, 2);
        CornerRadius = new CornerRadius(10);
        IsTabStop = true;
        UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "Film " + a.Name);
        AutomationProperties.SetHelpText(this, "Spacja: odtwórz albo zatrzymaj. Strzałki: przewiń o 5 sekund. F: pełny ekran. M: wycisz.");
        KeyDown += (_, e) => { if (Key(e.Key, ReferenceEquals(e.OriginalSource, this))) e.Handled = true; };
        Loaded += (_, _) => { _loaded = true; Sync(); };
        Unloaded += (_, _) => { _loaded = false; if (!_isFull) Pause(); }; // przewinięcie / inny kanał — film nie gra dalej w tle
        Wire(_mp, this);
        Sync();
        MediaViews.DemoCreated(this, a.Id);
    }

    // ── zdarzenia odtwarzacza (z wątku Windows → wątek okna) ──

    /// <summary>
    /// Obsługi zdarzeń MediaPlayer trzymają widok tylko słabo: odtwarzacz to obiekt Windows spoza drzewa XAML, więc silne odwołanie
    /// (odtwarzacz → obsługa → widok → odtwarzacz) zatrzymałoby w pamięci każdy film z przewiniętego czatu.
    /// </summary>
    static void Wire(MediaPlayer mp, VideoView v)
    {
        var wr = new WeakReference<VideoView>(v);
        var dq = v._dq;
        void Post(Action<VideoView> f) => dq.TryEnqueue(() => { if (wr.TryGetTarget(out var x)) f(x); });
        mp.MediaOpened += (_, _) => Post(x => x.OnOpened());
        mp.MediaEnded += (_, _) => Post(x => x.OnEnded());
        mp.MediaFailed += (_, e) => { var m = $"{e.Error}: {e.ErrorMessage}"; Post(x => x.OnFailed(m)); };
        mp.PlaybackSession.PlaybackStateChanged += (_, _) => Post(x => x.OnState());
    }

    void OnOpened() { Fit(); Sync(); }

    void OnState()
    {
        var st = State();
        if (st == MediaPlaybackState.Playing) { _want = true; _started = true; StartTick(); }
        // zatrzymany z zewnątrz (inny film albo wiadomość głosowa, klawisz multimedialny) — nie zaraz po ▶, gdy Windows jeszcze otwiera plik
        else if (st == MediaPlaybackState.Paused && _want && Environment.TickCount64 - _playAt > 800) { _want = false; StopTick(); }
        Sync();
    }

    void OnEnded()
    {
        _want = false;
        StopTick();
        try { _mp.PlaybackSession.Position = TimeSpan.Zero; } catch { }
        Sync();
    }

    void OnFailed(string why)
    {
        App.Log($"Film: nie da się odtworzyć załącznika {_a.Id} ({why})"); // 6.10.2: bez nazwy pliku (dziennik trafia do raportów błędów)
        _failed = true;
        _want = false;
        StopTick();
        if (_error is null && !_a.Processing)
        {
            _error = Badge("Nie udało się odtworzyć filmu");
            _stage.Children.Insert(_stage.Children.IndexOf(_big), _error);
        }
        Sync();
    }

    // ── sterowanie ──

    void Toggle() { if (_want) Pause(); else Play(); }

    void Play()
    {
        // 6.10.2: administrator wyłączył nowy odtwarzacz (wyłącznik z panelu) już po narysowaniu tej wiadomości — ten film gra w dawnym
        if (!_isFull && MediaViews.LegacyWanted) { ToLegacy(); return; }
        // po błędzie (np. film jeszcze w przerabianiu na serwerze) ▶ próbuje wczytać go od nowa
        if (_failed)
        {
            _failed = false;
            if (_error is not null) { _stage.Children.Remove(_error); _error = null; }
            try { _mp.Source = MediaSource.CreateFromUri(_src); } catch (Exception ex) { App.Log("Film: " + ex.Message); }
        }
        MediaViews.PlayOnly(_mp); // jeden film / dźwięk naraz
        _want = true;
        _playAt = Environment.TickCount64;
        try { _mp.Volume = _volume; _mp.IsMuted = _muted; _mp.Play(); }
        catch (Exception ex) { App.Log("Film: " + ex.Message); }
        StartTick();
        Sync();
    }

    /// <summary>6.10.2: zamiana na dawny odtwarzacz Windows (od razu gra); ten widok już niczym nie steruje.</summary>
    void ToLegacy()
    {
        _legacy = true;
        _want = false;
        StopTick();
        try { _mp.Pause(); _mp.Source = null; } catch { }
        App.Log("Film: dawny odtwarzacz (nowy wyłączony przez administratora)"); // bez nazwy pliku — dziennik trafia do raportów błędów
        Content = MediaViews.Legacy(_url, _a, _posterUri, autoPlay: true);
    }

    void Pause()
    {
        _want = false;
        try { _mp.Pause(); } catch { }
        StopTick();
        Sync();
    }

    /// <summary>Licznik czasu tylko w trakcie grania; po zatrzymaniu znika (nowy przy następnym ▶).</summary>
    void StartTick()
    {
        if (_tick is not null) { if (!_tick.IsRunning) _tick.Start(); return; }
        var t = _dq.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(250);
        var wr = new WeakReference<VideoView>(this);
        t.Tick += (s, _) => { if (wr.TryGetTarget(out var x)) x.OnTick(); else s.Stop(); };
        _tick = t;
        t.Start();
    }

    void StopTick()
    {
        if (_tick is null) return;
        _tick.Stop();
        _tick = null;
    }

    void OnTick()
    {
        // ▶ bez skutku (plik się nie otworzył): po 4 s licznik staje, zamiast liczyć w nieskończoność
        if (_want && State() is not (MediaPlaybackState.Playing or MediaPlaybackState.Opening or MediaPlaybackState.Buffering) && Environment.TickCount64 - _playAt > 4000)
        {
            _want = false;
            StopTick();
        }
        Sync();
        // pełny ekran: pasek znika po chwili bez ruchu myszy (przy zrzutach w CI zostaje)
        if (_isFull && _want && !_dragging && _volFly?.IsOpen != true && Options.Screenshot is null && Environment.TickCount64 - _lastMove > 2800) ShowBar(false);
    }

    MediaPlaybackState State() { try { return _mp.PlaybackSession.PlaybackState; } catch { return MediaPlaybackState.None; } }
    double Pos() { try { return _mp.PlaybackSession.Position.TotalSeconds; } catch { return 0; } }
    bool CanSeek() { try { return _mp.PlaybackSession.CanSeek && Dur() > 0; } catch { return false; } }

    /// <summary>Długość: z odtwarzacza, a zanim plik się otworzy — z serwera (6.6).</summary>
    double Dur()
    {
        try { if (_mp.PlaybackSession.NaturalDuration.TotalSeconds is > 0 and var d) return d; } catch { }
        return _a.Duration is > 0 ? _a.Duration.Value : 0;
    }

    double At(double x) => (_track.ActualWidth > 0 ? Math.Clamp(x / _track.ActualWidth, 0, 1) : 0) * Dur();

    void SeekTo(double s, bool now)
    {
        var d = Dur();
        if (d <= 0) return;
        _dragAt = s = Math.Clamp(s, 0, d);
        _started = true; // przewinięty przed ▶ — klatka z filmu zamiast podglądu
        // przy przeciąganiu najwyżej ~8 przewinięć na sekundę (film z serwera nie musi doczytywać każdego piksela drogi)
        if (now || Environment.TickCount64 - _lastSeek > 120)
        {
            _lastSeek = Environment.TickCount64;
            try { _mp.PlaybackSession.Position = TimeSpan.FromSeconds(s); } catch { }
        }
        Sync();
    }

    void SeekBy(double ds) { if (CanSeek()) SeekTo((_dragging ? _dragAt : Pos()) + ds, true); }

    void SetVolume(double v, bool? muted = null)
    {
        _volume = Math.Clamp(v, 0, 1);
        _muted = muted ?? _volume <= 0;
        try { _mp.Volume = _volume; _mp.IsMuted = _muted; } catch { }
        ShowVolIcon();
    }

    void ShowVolIcon()
    {
        var off = _muted || _volume <= 0;
        _volOn.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
        _volOff.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
    }

    static string VolGlyph() => _muted || _volume <= 0 ? "\uE74F" : "\uE767";

    /// <summary>Głośność: suwak w okienku nad przyciskiem (tworzony dopiero po kliknięciu — filmy w czacie nie trzymają po jednym).</summary>
    void ShowVolume()
    {
        var slider = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, Width = 150, VerticalAlignment = VerticalAlignment.Center, Value = _muted ? 0 : Math.Round(_volume * 100) };
        AutomationProperties.SetName(slider, "Głośność");
        Button mute = null!;
        void Refresh()
        {
            ((FontIcon)mute.Content).Glyph = VolGlyph();
            var tip = _muted || _volume <= 0 ? "Włącz dźwięk" : "Wycisz";
            ToolTipService.SetToolTip(mute, tip);
            AutomationProperties.SetName(mute, tip);
            _syncing = true;
            slider.Value = _muted ? 0 : Math.Round(_volume * 100);
            _syncing = false;
        }
        mute = U.IconButton(VolGlyph(), "Wycisz", () => { SetVolume(_volume <= 0 ? .6 : _volume, !_muted && _volume > 0); Refresh(); }, 15, 32);
        slider.ValueChanged += (_, e) => { if (_syncing) return; SetVolume(e.NewValue / 100); ((FontIcon)mute.Content).Glyph = VolGlyph(); };
        Refresh();
        _volFly = new Flyout { Content = U.H(6, mute, slider), Placement = FlyoutPlacementMode.Top };
        _volFly.Closed += (_, _) => { _volFly = null; Wake(); };
        _volFly.ShowAt(_volBtn);
    }

    bool Key(VirtualKey k, bool self)
    {
        if (_legacy) return false; // dawny odtwarzacz ma własne klawisze
        switch (k)
        {
            case VirtualKey.Space or VirtualKey.Enter when self: Toggle(); return true; // na przycisku Spacja klika przycisk
            case VirtualKey.K: Toggle(); return true;
            case VirtualKey.Left or VirtualKey.J: SeekBy(-5); return true;
            case VirtualKey.Right or VirtualKey.L: SeekBy(5); return true;
            case VirtualKey.M: SetVolume(_volume <= 0 ? .6 : _volume, !_muted && _volume > 0); return true;
            case VirtualKey.F: ToggleFull(); return true;
            case VirtualKey.Escape when _isFull: ExitFull(); return true;
            case VirtualKey.Up when _isFull: SetVolume(_volume + .1, false); return true;
            case VirtualKey.Down when _isFull: SetVolume(_volume - .1); return true;
        }
        return false;
    }

    void FocusSelf(FocusState how)
    {
        try { if (_isFull) _host?.Focus(how); else Focus(how); } catch { }
    }

    // ── pełny ekran: obraz z przyciskami przenoszony na warstwę nad całym oknem, okno na cały ekran (jak transmisja) ──

    void ToggleFull() { if (_isFull) ExitFull(); else EnterFull(); }

    void EnterFull()
    {
        if (_isFull || _legacy || App.Window is not { } win || XamlRoot is null) return;
        _slot.Children.Remove(_stage);
        var host = _host = new UserControl { Content = new Grid { Background = U.B("#ff000000") }.Add(_stage), IsTabStop = true, UseSystemFocusVisuals = false };
        AutomationProperties.SetName(host, "Film na pełnym ekranie: " + _a.Name);
        host.KeyDown += (_, e) => { if (Key(e.Key, ReferenceEquals(e.OriginalSource, host))) e.Handled = true; };
        host.Loaded += (_, _) => host.Focus(FocusState.Programmatic);
        _isFull = true;
        Resize();
        win.SetCover(host, ExitFull); // przebudowa okna (motyw, wylogowanie) zamyka pełny ekran
        Wake();
    }

    void ExitFull()
    {
        if (!_isFull) return;
        _isFull = false;
        if (_stage.Parent is Panel p) p.Children.Remove(_stage);
        if (_host is not null) { _host = null; App.Window?.SetCover(null); }
        _slot.Children.Add(_stage);
        Resize();
        ShowBar(true);
        if (!_loaded) Pause(); // czat zmienił się pod spodem — film wraca tam, gdzie go nie widać
        else { FocusSelf(FocusState.Programmatic); BringBack(); }
    }

    /// <summary>
    /// Po wyjściu z pełnego ekranu okno wraca do poprzedniego rozmiaru, a czat (rozciągnięty na chwilę na cały ekran) zostaje
    /// przewinięty gdzie indziej — film z paskiem ma być znów cały widoczny. Kilka prób, bo okno zmienia rozmiar z opóźnieniem.
    /// </summary>
    async void BringBack()
    {
        try
        {
            foreach (var ms in new[] { 60, 250, 500 })
            {
                await Task.Delay(ms);
                if (_isFull || !_loaded) return;
                (Parent as FrameworkElement ?? this).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            }
        }
        catch (Exception ex) { App.Log("Film (powrót z pełnego ekranu): " + ex.Message); }
    }

    /// <summary>Rozmiary paska: w czacie jak na makiecie, na pełnym ekranie większe.</summary>
    void Resize()
    {
        var f = _isFull;
        _bar.Height = f ? 46 : 34;
        _bar.CornerRadius = new CornerRadius(f ? 14 : 12);
        _bar.Margin = f ? U.Th(24, 0, 24, 22) : U.Th(6);
        _bar.Padding = U.Th(f ? 12 : 8, 0);
        foreach (var b in new[] { _playBtn, _volBtn, _fullBtn }) { b.Width = b.Height = f ? 32 : 24; b.CornerRadius = new CornerRadius(f ? 16 : 12); }
        _playIco.Width = _playIco.Height = _pauseIco.Width = _pauseIco.Height = f ? 14 : 11;
        _volOn.Width = _volOn.Height = _volOff.Width = _volOff.Height = _fullOn.Width = _fullOn.Height = _fullOff.Width = _fullOff.Height = f ? 18 : 14;
        _fullOn.Visibility = f ? Visibility.Collapsed : Visibility.Visible;
        _fullOff.Visibility = f ? Visibility.Visible : Visibility.Collapsed;
        var tip = f ? "Wyjdź z pełnego ekranu (Esc)" : "Pełny ekran";
        ToolTipService.SetToolTip(_fullBtn, tip);
        AutomationProperties.SetName(_fullBtn, tip);
        _time.FontSize = f ? 13.5 : 11.5;
        var gap = f ? 12 : 7;
        _track.Margin = _time.Margin = _volBtn.Margin = _fullBtn.Margin = U.Th(gap, 0, 0, 0);
        _rail.Height = _fill.Height = f ? 5 : 4;
        _thumb.Width = _thumb.Height = f ? 13 : 10;
        _big.Width = _big.Height = f ? 76 : 52;
        _big.CornerRadius = new CornerRadius(f ? 38 : 26);
        _bigIco.Width = _bigIco.Height = f ? 28 : 20;
        Paint();
    }

    void Wake()
    {
        _lastMove = Environment.TickCount64;
        ShowBar(true);
    }

    void ShowBar(bool on)
    {
        if (_barShown == on) return;
        _barShown = on;
        _bar.Opacity = on ? 1 : 0;
        _bar.IsHitTestVisible = on;
    }

    // ── wygląd ──

    /// <summary>Co zmieścić w pasku tej szerokości: kolejno chowamy głośność, długość filmu, a w ostateczności czas.</summary>
    void Fit()
    {
        var inner = _barW - _bar.Padding.Left - _bar.Padding.Right - _bar.BorderThickness.Left - _bar.BorderThickness.Right;
        if (inner <= 0) return;
        var d = Dur();
        double gap = _track.Margin.Left, btn = _playBtn.Width, minTrack = _isFull ? 120 : 40;
        double full = TextW(Digits0(d > 0 ? $"{Fmt(d)} / {Fmt(d)}" : "0:00")), shortW = TextW(Digits0(Fmt(d)));
        double Need(double t, bool vol) => btn + gap + minTrack + (t > 0 ? gap + t : 0) + (vol ? gap + btn : 0) + gap + btn;
        var (mode, vol) = Need(full, true) <= inner ? (2, true) : Need(full, false) <= inner ? (2, false) : Need(shortW, false) <= inner ? (1, false) : (0, false);
        _timeMode = mode;
        _time.Visibility = mode > 0 ? Visibility.Visible : Visibility.Collapsed;
        _time.MinWidth = mode == 2 ? full : mode == 1 ? shortW : 0; // stała szerokość — postęp nie drga, gdy zmieniają się cyfry
        _volBtn.Visibility = vol ? Visibility.Visible : Visibility.Collapsed;
        Sync();
    }

    void Sync()
    {
        var d = Dur();
        var pos = _dragging ? _dragAt : Pos();
        Paint(d > 0 ? Math.Clamp(pos / d, 0, 1) : 0);
        var text = _timeMode switch
        {
            2 => d > 0 ? $"{Fmt(pos)} / {Fmt(d)}" : Fmt(pos),
            1 => !_started && pos < .5 && d > 0 ? Fmt(d) : Fmt(pos), // przed ▶ w wąskim filmie: długość zamiast „0:00”
            _ => "",
        };
        if (_time.Text != text) _time.Text = text;
        if (_shownPlaying != _want)
        {
            _shownPlaying = _want;
            _playIco.Visibility = _want ? Visibility.Collapsed : Visibility.Visible;
            _pauseIco.Visibility = _want ? Visibility.Visible : Visibility.Collapsed;
            var name = _want ? "Pauza" : "Odtwórz";
            ToolTipService.SetToolTip(_playBtn, name);
            AutomationProperties.SetName(_playBtn, name);
            _big.Opacity = _want ? 0 : 1;
            if (!_want) ShowBar(true);
        }
        if (_started && _poster is { Opacity: > 0 } && (State() == MediaPlaybackState.Playing || !_want)) _poster.Opacity = 0;
        ShowVolIcon(); // głośność mogła się zmienić w innym filmie
    }

    double _ratio;
    void Paint(double? r = null)
    {
        if (r is { } v) _ratio = v;
        var tw = _track.ActualWidth;
        if (tw <= 0) return;
        var x = Math.Round(_ratio * tw, 1);
        _fill.Width = x;
        _thumbX.X = x - _thumb.Width / 2; // przesunięcie bez układu — uchwyt na końcu toru nie jest przycinany
    }

    double TextW(string s)
    {
        double w = 0;
        try
        {
            var m = _meas ??= new TextBlock { FontFamily = Theme.Font, TextWrapping = TextWrapping.NoWrap };
            m.FontSize = _time.FontSize;
            m.FontWeight = _time.FontWeight;
            Typography.SetNumeralAlignment(m, FontNumeralAlignment.Tabular);
            m.Text = s;
            m.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            w = m.DesiredSize.Width;
        }
        catch { }
        return w > 1 ? Math.Ceiling(w) + 1 : s.Length * _time.FontSize * .64; // zapas, gdyby pomiar się nie udał
    }

    static string Digits0(string s) => new([.. s.Select(c => char.IsDigit(c) ? '0' : c)]);

    static string Fmt(double s)
    {
        if (double.IsNaN(s) || s < 0) s = 0;
        var t = TimeSpan.FromSeconds(Math.Floor(s));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    Border Badge(string text) => new()
    {
        Background = U.B("#b3000000"), CornerRadius = new CornerRadius(8), Padding = U.Th(9, 4), Margin = U.Th(8), MaxWidth = Math.Max(60, _w - 16),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Child = U.T(text, 12, U.Semi, U.B("#ffffff")),
    };

    static Button BarButton(UIElement icon, string name, Action click, bool light)
    {
        var b = new Button
        {
            Content = icon, Width = 24, Height = 24, Padding = U.Th(0), CornerRadius = new CornerRadius(12), Background = Theme.Transparent,
            BorderThickness = U.Th(0), VerticalAlignment = VerticalAlignment.Center, Margin = U.Th(7, 0, 0, 0),
        };
        b.Resources["ButtonBackgroundPointerOver"] = light ? U.W(.08) : U.WW(.14);
        b.Resources["ButtonBackgroundPressed"] = light ? U.W(.14) : U.WW(.22);
        ToolTipService.SetToolTip(b, name);
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return Motion.Pressable(b, .88f);
    }

    /// <summary>▶ jak na makiecie (trójkąt z SVG „M8 5v14l11-7z”, lekko w prawo dla optycznego środka).</summary>
    static Viewbox PlayShape(double size, Brush fill) => new()
    {
        Width = size, Height = size, IsHitTestVisible = false,
        Child = new Canvas { Width = 24, Height = 24, Children = { new Polygon { Fill = fill, Points = { new(8, 5), new(8, 19), new(19, 12) } } } },
    };

    /// <summary>Linie o grubości 2 na siatce 24×24 (jak SVG z makiety: „M4 9V4h5…”).</summary>
    static Viewbox Strokes(double size, Brush stroke, params Windows.Foundation.Point[][] lines)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        foreach (var pts in lines)
        {
            var pl = new Polyline { Stroke = stroke, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            foreach (var p in pts) pl.Points.Add(p);
            c.Children.Add(pl);
        }
        return new Viewbox { Width = size, Height = size, IsHitTestVisible = false, Child = c };
    }

    /// <summary>Głośnik z makiety („M11 5 6 9H3v6h3l5 4z”) z falą albo — wyciszony — z krzyżykiem.</summary>
    static Viewbox Speaker(double size, Brush stroke, bool muted)
    {
        var v = Strokes(size, stroke, new Windows.Foundation.Point[] { new(11, 5), new(6, 9), new(3, 9), new(3, 15), new(6, 15), new(11, 19), new(11, 5) });
        var c = (Canvas)v.Child;
        if (muted)
        {
            foreach (var pts in new Windows.Foundation.Point[][] { [new(16, 9.5), new(21, 14.5)], [new(21, 9.5), new(16, 14.5)] })
            {
                var x = new Polyline { Stroke = stroke, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                foreach (var p in pts) x.Points.Add(p);
                c.Children.Add(x);
            }
        }
        else
        {
            var fig = new PathFigure { StartPoint = new(15.5, 8.5), IsClosed = false, IsFilled = false };
            fig.Segments.Add(new ArcSegment { Point = new(15.5, 15.5), Size = new(4.5, 4.5), SweepDirection = SweepDirection.Clockwise });
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            c.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Stroke = stroke, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Data = geo });
        }
        return v;
    }

    static Viewbox PauseShape(double size, Brush fill)
    {
        Rectangle Bar(double x) => new Rectangle { Width = 4, Height = 14, RadiusX = 1, RadiusY = 1, Fill = fill }.With(r => { Canvas.SetLeft(r, x); Canvas.SetTop(r, 5); });
        return new Viewbox { Width = size, Height = size, IsHitTestVisible = false, Child = new Canvas { Width = 24, Height = 24, Children = { Bar(6), Bar(14) } } };
    }

    // ── tryb pokazowy (CI) ──

    internal void DemoPlay() => Play();
    internal void DemoPause() => Pause();
    internal void DemoFull() => EnterFull();
    internal void DemoExitFull() => ExitFull();
    internal void DemoShow()
    {
        try { (Parent as FrameworkElement ?? this).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 1 }); }
        catch (Exception ex) { App.Log("Film (pokaz): " + ex.Message); }
    }
    internal void DemoSeek(double sec) => SeekTo(sec, true);

    /// <summary>Czeka, aż film dojdzie do danej sekundy (maszyna CI bez karty graficznej otwiera plik nawet 2 s).</summary>
    internal async Task DemoWait(double sec, int maxMs)
    {
        for (var t = 0; t < maxMs && Pos() < sec; t += 100) await Task.Delay(100);
    }

    internal string DemoState()
    {
        try
        {
            var s = _mp.PlaybackSession;
            return $"{s.PlaybackState}, {s.Position.TotalSeconds:0.0} z {Dur():0.0} s, obraz {s.NaturalVideoWidth}×{s.NaturalVideoHeight}, film {ActualWidth:0}×{ActualHeight:0}, " +
                $"pasek {_bar.ActualWidth:0}×{_bar.ActualHeight:0} (czas {_timeMode}, głośność {(_volBtn.Visibility == Visibility.Visible ? "tak" : "nie")}), „{_time.Text}”, pełny ekran: {(_isFull ? "tak" : "nie")}";
        }
        catch (Exception ex) { return "błąd: " + ex.Message; }
    }
}
