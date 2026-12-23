using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Affiche la page courante. À chaque changement, la nouvelle page monte de quelques pixels en apparaissant.
/// L'animation tourne sur le fil de rendu : elle reste fluide pendant que la page se construit, et la page
/// répond aux clics tout de suite.
/// </summary>
public sealed class PageHost : ContentControl
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(220);
    private static readonly Easing Ease = new SplineEasing(0.23, 1, 0.32, 1);

    protected override Type StyleKeyOverride => typeof(ContentControl);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty && change.OldValue is not null && Motion.Enabled)
        {
            Enter();
        }
    }

    private void Enter()
    {
        if (Presenter is null || ElementComposition.GetElementVisual(Presenter) is not { } visual)
        {
            return;
        }

        var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = Duration;
        opacity.InsertKeyFrame(0, 0, Ease);
        opacity.InsertKeyFrame(1, 1, Ease);
        var offset = visual.Compositor.CreateVector3DKeyFrameAnimation();
        offset.Duration = Duration;
        offset.InsertKeyFrame(0, new Vector3D(0, 14, 0), Ease);
        offset.InsertKeyFrame(1, new Vector3D(0, 0, 0), Ease);
        visual.StartAnimation("Opacity", opacity);
        visual.StartAnimation("Offset", offset);
    }
}
