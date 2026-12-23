using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SoluPulse.Desktop.ViewModels;
using Path = Avalonia.Controls.Shapes.Path;

namespace SoluPulse.Desktop.Views;

/// <summary>
/// Visite guidée posée sur la fenêtre : un voile sombre, une ouverture autour de la partie expliquée et une
/// carte à côté. Échap la passe ; les flèches changent d'étape.
/// </summary>
public sealed partial class TourView : UserControl
{
    private const double Gap = 18;
    private const double Margins = 8;

    private readonly Canvas _stage;
    private readonly Border _shield;
    private readonly Path _shade;
    private readonly Border _halo;
    private readonly Border _card;
    private TourViewModel? _tour;
    private Rect? _lit;
    private Size _drawn;

    public TourView()
    {
        AvaloniaXamlLoader.Load(this);
        _stage = this.FindControl<Canvas>("Stage")!;
        _shield = this.FindControl<Border>("Shield")!;
        _shade = this.FindControl<Path>("Shade")!;
        _halo = this.FindControl<Border>("Halo")!;
        _card = this.FindControl<Border>("Card")!;
        DataContextChanged += (_, _) => Follow(DataContext as TourViewModel);

        // La page glisse, défile ou change de taille : l'ouverture suit la partie éclairée.
        LayoutUpdated += (_, _) => Place(force: false);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    /// <summary>Place la carte à droite de la partie éclairée, sinon à gauche, dessous, dessus, et toujours dans la fenêtre.</summary>
    internal static Point CardPosition(Size stage, Rect? lit, Size card)
    {
        if (lit is not { } target)
        {
            return new Point((stage.Width - card.Width) / 2, (stage.Height - card.Height) / 2);
        }

        double x, y;
        if (target.Right + Gap + card.Width <= stage.Width)
        {
            (x, y) = (target.Right + Gap, target.Center.Y - (card.Height / 2));
        }
        else if (target.Left - Gap - card.Width >= 0)
        {
            (x, y) = (target.Left - Gap - card.Width, target.Center.Y - (card.Height / 2));
        }
        else
        {
            x = target.Center.X - (card.Width / 2);

            // Quand la carte ne tient ni dessous ni dessus, le côté le plus libre cache le moins.
            var (below, above) = (stage.Height - target.Bottom, target.Top);
            y = below >= Gap + card.Height || (above < Gap + card.Height && below >= above) ? target.Bottom + Gap : target.Top - Gap - card.Height;
        }

        return new Point(
            Math.Clamp(x, Gap, Math.Max(Gap, stage.Width - card.Width - Gap)),
            Math.Clamp(y, Gap, Math.Max(Gap, stage.Height - card.Height - Gap)));
    }

    private void Follow(TourViewModel? tour)
    {
        if (_tour is not null)
        {
            _tour.PropertyChanged -= OnTourChanged;
        }

        _tour = tour;
        if (tour is not null)
        {
            tour.PropertyChanged += OnTourChanged;
            Show();
        }
    }

    private void OnTourChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TourViewModel.Running) or nameof(TourViewModel.Step))
        {
            Show();
        }
    }

    private void Show()
    {
        if (_tour is not { Running: true })
        {
            return;
        }

        this.FindControl<TextBlock>("ForwardText")!.Text = _tour.IsWelcome ? "Commencer la visite" : "Suivant";

        // Après la mise en page : la page d'accueil vient peut-être d'être affichée.
        Dispatcher.UIThread.Post(() =>
        {
            Find(_tour.Step.Target)?.BringIntoView();
            Place(force: true);
            this.FindControl<Button>(_tour.IsLast ? "Diagnose" : "Forward")!.Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }

    private void Place(bool force)
    {
        if (_tour is not { Running: true } || Bounds.Width <= 0 || !IsEffectivelyVisible)
        {
            return;
        }

        var size = Bounds.Size;
        var lit = Lit(size);
        _card.Measure(size);
        var position = CardPosition(size, lit, _card.DesiredSize);
        if (!force && lit == _lit && size == _drawn && Canvas.GetLeft(_card) == position.X && Canvas.GetTop(_card) == position.Y)
        {
            return;
        }

        (_lit, _drawn) = (lit, size);
        (_shield.Width, _shield.Height) = (size.Width, size.Height);
        Geometry all = new RectangleGeometry(new Rect(size));
        _shade.Data = lit is { } hole ? new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(hole, 16, 16)) : all;
        _halo.IsVisible = lit is not null;
        if (lit is { } frame)
        {
            Canvas.SetLeft(_halo, frame.X);
            Canvas.SetTop(_halo, frame.Y);
            (_halo.Width, _halo.Height) = (frame.Width, frame.Height);
        }

        Canvas.SetLeft(_card, position.X);
        Canvas.SetTop(_card, position.Y);
    }

    private Rect? Lit(Size size) =>
        Find(_tour!.Step.Target) is { Bounds: { Width: > 0, Height: > 0 } } target && target.TranslatePoint(default, _stage) is { } origin
            ? new Rect(origin, target.Bounds.Size).Inflate(Margins).Intersect(new Rect(size).Deflate(4)) is { Width: > 0, Height: > 0 } visible ? visible : null
            : null;

    private Control? Find(string name)
    {
        if (name.Length == 0 || TopLevel.GetTopLevel(this) is not { } window)
        {
            return null;
        }

        if (name.StartsWith("menu:", StringComparison.Ordinal))
        {
            var entry = Named(window, "NavigationList") is ListBox menu ? menu.ContainerFromIndex(int.Parse(name.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture)) : null;
            return entry is null ? null : Named(entry, "Body") ?? entry;
        }

        return Named(window, name);
    }

    private static Control? Named(Visual root, string name) =>
        root.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var command = e.Key switch
        {
            Key.Escape => _tour?.FinishCommand,
            Key.Right or Key.PageDown => _tour?.NextCommand,
            Key.Left or Key.PageUp => _tour?.PreviousCommand,
            _ => null,
        };
        if (command is not null)
        {
            command.Execute(null);
            e.Handled = true;
        }
    }
}
