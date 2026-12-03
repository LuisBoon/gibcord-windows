using System.Numerics;
using GibCord.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace GibCord.App.Ui;

/// <summary>
/// 6.9.1 (1A „Wybuch”): super reakcje. Chip z kolorowym pierścieniem, a w chwili nadania emoji wylatują z niego jak fajerwerk — raz, ok. 1,2 s,
/// na osobnej warstwie nad czatem (układ wiadomości się nie rusza). Przy „Mniej ruchu” zostaje sam pierścień.
/// Wejście: menu wiadomości „Super reakcja” oraz Shift + klik w emoji (okienko reakcji, pasek nad wiadomością, chip).
/// </summary>
static class SuperUi
{
    public static bool On(Shell sh) => sh.C.Feature("superReactions");

    /// <summary>Czy trzymany jest Shift (pytane w chwili kliknięcia).</summary>
    public static bool Shift
    {
        get { try { return (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0; } catch { return false; } }
    }

    static readonly string[] Dark = ["#ffb98f", "#e8708f", "#c3a6ff", "#7cc7ff"], Bright = ["#ff8a4d", "#d8447a", "#8b5cf6", "#2b8bd6"];

    /// <summary>Pierścień wokół chipa: ramka na wierzchu, wysunięta o 1 px — nie zmienia rozmiaru chipa ani rzędu.</summary>
    public static FrameworkElement Ring(Border chip)
    {
        var c = Theme.Light ? Bright : Dark;
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        for (var i = 0; i < c.Length; i++) brush.GradientStops.Add(new GradientStop { Offset = i / (c.Length - 1.0), Color = U.C(c[i]) });
        chip.BorderBrush = Theme.Transparent;
        chip.Background = U.Alpha("#e8708f", Theme.Light ? .16 : .2);
        return new Grid().Add(chip, new Border { BorderBrush = brush, BorderThickness = U.Th(2), CornerRadius = new CornerRadius(9), Margin = U.Th(-1), IsHitTestVisible = false });
    }

    /// <summary>Okienko emoji do reakcji; z włączonymi super reakcjami ma na górze przełącznik „Super reakcja”.</summary>
    public static void Pick(FrameworkElement anchor, ChatView v, Message m, bool super = false)
    {
        if (!On(v.Sh)) { EmojiPicker.Show(anchor, v, emo => v.React(m, emo)); return; }
        var on = super;
        var label = U.T("Super reakcja", 13, U.Bold);
        var hint = U.T("albo Shift + klik", 11.5, null, Theme.Mu2);
        var b = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = 36, Padding = U.Th(12, 0), CornerRadius = new CornerRadius(10), BorderThickness = U.Th(1.5) };
        b.Content = new Grid { ColumnSpacing = 8 }.Cols("auto", "*", "auto").Add(U.T("✨", 14).At(0, 0), label.At(0, 1), hint.At(0, 2));
        void Draw()
        {
            b.Background = on ? U.Alpha("#e8708f", .2) : U.W(.06);
            b.BorderBrush = on ? Theme.Accent : U.W(.12);
            hint.Text = on ? "włączona" : "albo Shift + klik";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, on ? "Super reakcja: włączona" : "Super reakcja: wyłączona");
        }
        b.Click += (_, _) => { on = !on; Draw(); };
        Draw();
        Picker.Show(anchor, v, Picker.Tab.Emoji, emo => v.React(m, emo, on || Shift), null, null, emojiOnly: true, top: b);
    }

    static int _live;

    /// <summary>Fajerwerk z punktu (x, y) warstwy. Najwyżej 4 naraz — przy zasypie super reakcji okno nie może się zadławić.</summary>
    public static void Fire(Canvas layer, double x, double y, Func<FrameworkElement> emoji)
    {
        if (!Motion.On || Saver.Quiet || _live >= 4) return;
        _live++;
        var rnd = Random.Shared;
        var group = new Canvas { IsHitTestVisible = false };
        Canvas.SetLeft(group, x);
        Canvas.SetTop(group, y);
        layer.Children.Add(group);
        var done = false;
        void End()
        {
            if (done) return;
            done = true;
            _live--;
            layer.Children.Remove(group);
        }
        var timer = layer.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(1300);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => End();
        timer.Start();
        group.Unloaded += (_, _) => End(); // zmiana kanału w trakcie
        void Go()
        {
            const int n = 12;
            for (var i = 0; i < n; i++)
            {
                var el = emoji();
                el.Opacity = 0;
                Canvas.SetLeft(el, -12);
                Canvas.SetTop(el, -12);
                group.Children.Add(el);
                var a = -Math.PI / 2 + (i + .5) / n * Math.PI * 2 + (rnd.NextDouble() - .5) * .35;
                var r = (i % 2 == 1 ? 62 : 92) * (.85 + rnd.NextDouble() * .3);
                Motion.Firework(el, new Vector3((float)(Math.Cos(a) * r), (float)(Math.Sin(a) * r * .8 - 14), 0), i % 2 == 1 ? .8f : 1.1f, (float)((rnd.NextDouble() - .5) * 150), 1080 + rnd.NextDouble() * 120);
            }
        }
        if (group.IsLoaded) Go(); else group.Loaded += (_, _) => { if (!done && group.Children.Count == 0) Go(); }; // animacja dopiero na ekranie
    }
}
