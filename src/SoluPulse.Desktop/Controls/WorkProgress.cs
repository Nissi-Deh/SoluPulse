using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using SoluPulse.Desktop.Services;

namespace SoluPulse.Desktop.Controls;

/// <summary>
/// Travail en cours : le tracé de pouls en mouvement et le pourcentage à côté. Quand l'outil donne son avancement
/// (<see cref="Value"/>), c'est lui qui est affiché. Sinon, il est estimé d'après la durée habituelle
/// (<see cref="Expected"/>) et annoncé comme tel, « environ 40 % ». Il ne recule jamais et n'atteint pas 100 avant la fin.
/// </summary>
public sealed class WorkProgress : TemplatedControl
{
    public static readonly StyledProperty<bool> ActiveProperty =
        AvaloniaProperty.Register<WorkProgress, bool>(nameof(Active));

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<WorkProgress, double>(nameof(Value), double.NaN);

    public static readonly StyledProperty<double> ExpectedProperty =
        AvaloniaProperty.Register<WorkProgress, double>(nameof(Expected), 30);

    public static readonly StyledProperty<long> SinceProperty =
        AvaloniaProperty.Register<WorkProgress, long>(nameof(Since));

    public static readonly DirectProperty<WorkProgress, string> PercentTextProperty =
        AvaloniaProperty.RegisterDirect<WorkProgress, string>(nameof(PercentText), p => p.PercentText);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _started;
    private double _shown;
    private string _percentText = "";

    static WorkProgress()
    {
        IsVisibleProperty.OverrideDefaultValue<WorkProgress>(false);
        FocusableProperty.OverrideDefaultValue<WorkProgress>(false);
    }

    public WorkProgress()
    {
        _timer.Tick += (_, _) =>
        {
            IsVisible = Active;
            Update();
        };
    }

    public bool Active
    {
        get => GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    /// <summary>Avancement mesuré, de 0 à 100 ; NaN tant qu'il est inconnu.</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>Durée habituelle du travail, en secondes.</summary>
    public double Expected
    {
        get => GetValue(ExpectedProperty);
        set => SetValue(ExpectedProperty, value);
    }

    /// <summary>
    /// Début du travail (<see cref="Environment.TickCount64"/>), gardé par la page : l'estimation continue quand on la
    /// quitte et qu'on y revient. Zéro : le travail commence avec <see cref="Active"/>.
    /// </summary>
    public long Since
    {
        get => GetValue(SinceProperty);
        set => SetValue(SinceProperty, value);
    }

    public string PercentText
    {
        get => _percentText;
        private set => SetAndRaise(PercentTextProperty, ref _percentText, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActiveProperty)
        {
            _started = Environment.TickCount64;
            _shown = 0;
            IsVisible = false; // Affiché au premier passage de la minuterie : un travail instantané ne fait pas clignoter la page.
            Toggle();
        }
        else if (change.Property == ValueProperty && Active)
        {
            Update();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Toggle();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    private void Toggle()
    {
        _timer.IsEnabled = Active;
        if (Active)
        {
            Update();
        }
    }

    private void Update()
    {
        _shown = Next(_shown, Value, (Environment.TickCount64 - (Since > 0 ? Since : _started)) / 1000d, Expected);
        // Une mesure encore en dessous de ce qui est affiché laisse la main à l'estimation : elle reste « environ ».
        PercentText = Describe(_shown, Value >= Math.Floor(_shown));
        AutomationProperties.SetName(this, Loc.T($"Avancement : {PercentText}"));
    }

    /// <summary>Pourcentage à montrer après <paramref name="shown"/> : une étape qui repart de zéro ne le fait pas reculer.</summary>
    internal static double Next(double shown, double value, double elapsed, double expected) =>
        Math.Max(shown, double.IsNaN(value) ? Estimate(elapsed, expected) : Math.Clamp(value, 0, 99));

    internal static string Describe(double percent, bool measured) =>
        measured ? $"{Math.Floor(percent):0} %" : Loc.T($"environ {Math.Floor(percent):0} %");

    /// <summary>90 % à la fin de la durée habituelle, puis de plus en plus lentement vers 99 %.</summary>
    internal static double Estimate(double elapsed, double expected)
    {
        var part = Math.Max(0, elapsed) / Math.Max(1, expected);
        return part <= 1 ? 90 * part : 99 - (9 / part);
    }
}
