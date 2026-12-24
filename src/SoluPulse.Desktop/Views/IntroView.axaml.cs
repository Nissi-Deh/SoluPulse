using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using SoluPulse.Desktop.Controls;

namespace SoluPulse.Desktop.Views;

/// <summary>
/// Animation du logo à l'ouverture. La page se charge derrière pendant ce temps ; un clic ou une touche la passe,
/// et elle ne joue pas si Windows demande moins d'animations.
/// </summary>
public sealed partial class IntroView : UserControl
{
    private const double Hold = LogoMark.Length + 350;
    private const double Total = Hold + 300;

    private readonly LogoMark _mark;
    private readonly TextBlock _brand;
    private readonly TranslateTransform _rise = new();
    private readonly Stopwatch _clock = new();
    private TopLevel? _top;
    private Action? _done;

    public IntroView()
    {
        AvaloniaXamlLoader.Load(this);
        _mark = this.FindControl<LogoMark>("Mark")!;
        _brand = this.FindControl<TextBlock>("Brand")!;
        _brand.RenderTransform = _rise;
        PointerPressed += (_, _) => Finish();
    }

    /// <param name="done">Appelé une seule fois, quand la page est visible.</param>
    public void Play(Action done)
    {
        _done = done;
        _top = TopLevel.GetTopLevel(this);
        if (_top is null || !Motion.Enabled)
        {
            Finish();
            return;
        }

        IsVisible = true;
        Show(0);
        _top.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        _clock.Restart();
        _top.RequestAnimationFrame(OnFrame);

        // Une fenêtre réduite ne reçoit plus d'images : l'animation ne doit jamais rester devant la page.
        DispatcherTimer.RunOnce(Finish, TimeSpan.FromMilliseconds(Total + 600));
    }

    /// <summary>Place l'animation à un instant donné, en millisecondes.</summary>
    internal void Show(double time)
    {
        _mark.Time = Math.Min(time, LogoMark.Length);
        var brand = Math.Clamp((time - 1050) / 350, 0, 1);
        _brand.Opacity = brand;
        _rise.Y = 10 * Math.Pow(1 - brand, 3);
        Opacity = 1 - Math.Clamp((time - Hold) / (Total - Hold), 0, 1);
    }

    private void OnFrame(TimeSpan now)
    {
        if (_done is null)
        {
            return;
        }

        var time = _clock.Elapsed.TotalMilliseconds;
        if (time >= Total)
        {
            Finish();
            return;
        }

        Show(time);
        _top?.RequestAnimationFrame(OnFrame);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        // La touche passe l'animation sans agir sur la page cachée derrière ; Alt+F4 reste à Windows.
        e.Handled = !e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        Finish();
    }

    private void Finish()
    {
        if (_done is not { } done)
        {
            return;
        }

        _done = null;
        _top?.RemoveHandler(KeyDownEvent, OnKey);
        IsVisible = false;
        done();
    }
}
