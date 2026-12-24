using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Views;

public sealed partial class AppsView : UserControl
{
    /// <summary>Côté d'une icône dans la liste, sans l'échelle de l'écran.</summary>
    private const double IconSide = 32;

    private TopLevel? _window;

    private bool _insideList;

    public AppsView()
    {
        AvaloniaXamlLoader.Load(this);
        if (List is { } list)
        {
            // Avant la liste elle-même : sur Fin ou une flèche, elle défile seule et perd la ligne qui a le clavier.
            list.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
            list.GotFocus += OnListGotFocus;
            // Une ligne retirée pendant qu'elle a le clavier n'envoie pas LostFocus jusqu'ici : la propriété, elle, change toujours.
            list.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsKeyboardFocusWithinProperty && !list.IsKeyboardFocusWithin)
                {
                    SetInside(list, false);
                }
            };
        }
    }

    private ItemsControl? List => this.FindControl<ItemsControl>("AppList");

    private AppsViewModel? Apps => DataContext as AppsViewModel;

    // La page est recréée à chaque visite, pas son modèle : sans désabonnement, les anciennes resteraient en mémoire.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        if (Apps is { } apps && _window is not null)
        {
            apps.StageChanged += OnStageChanged;
            apps.Removing += OnRemoving;
            _window.ScalingChanged += OnScalingChanged;
            OnScalingChanged(null, EventArgs.Empty);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Apps is { } apps)
        {
            apps.StageChanged -= OnStageChanged;
            apps.Removing -= OnRemoving;
        }

        if (_window is not null)
        {
            _window.ScalingChanged -= OnScalingChanged;
            _window = null;
        }
    }

    /// <summary>Échap ferme la demande de confirmation, comme dans une fenêtre.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && (e.Source as StyledElement)?.DataContext is AppItem { IsConfirming: true } item)
        {
            Apps?.CloseCommand.Execute(item);
            e.Handled = true;
        }
    }

    /// <summary>Tab, flèches, Début et Fin passent d'une ligne à l'autre. Avalonia ne connaît que les lignes déjà construites,
    /// et dans l'ordre où il les réutilise : sans cela, le clavier sort de la liste avant la fin.</summary>
    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || Apps?.Rows is not { } rows || e.Source is not Control { DataContext: AppItem item } source || Row(item) is not { } row)
        {
            return;
        }

        var back = e.KeyModifiers == KeyModifiers.Shift;
        var index = rows.IndexOf(item);
        if (e.Key == Key.Tab && (back || e.KeyModifiers == KeyModifiers.None))
        {
            var buttons = Buttons(row);
            var next = buttons.FindIndex(b => b == source) + (back ? -1 : 1);
            if (next >= 0 && next < buttons.Count)
            {
                buttons[next].Focus(NavigationMethod.Tab);
                e.Handled = true;
            }
            else
            {
                // Après la dernière ligne, ou avant la première, Tab sort de la liste comme d'habitude.
                e.Handled = FocusFrom(index + (back ? -1 : 1), back ? -1 : 1, last: back, NavigationMethod.Tab);
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = e.Key switch
            {
                Key.Down => FocusFrom(index + 1, 1, last: false, NavigationMethod.Directional),
                Key.Up => FocusFrom(index - 1, -1, last: false, NavigationMethod.Directional),
                Key.Home => FocusFrom(0, 1, last: false, NavigationMethod.Directional),
                Key.End => FocusFrom(rows.Count - 1, -1, last: false, NavigationMethod.Directional),
                _ => false,
            };
        }
    }

    /// <summary>En arrivant dans la liste avec Tab, on commence par la première ligne (la dernière avec Maj), même si la page a défilé.</summary>
    private void OnListGotFocus(object? sender, GotFocusEventArgs e)
    {
        var entering = !_insideList;
        SetInside((ItemsControl)sender!, true);
        if (entering && e.NavigationMethod == NavigationMethod.Tab && Apps?.Rows is { Count: > 0 } rows)
        {
            var back = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            FocusFrom(back ? rows.Count - 1 : 0, back ? -1 : 1, last: back, NavigationMethod.Tab);
        }
    }

    /// <summary>« Once » fait sortir de la liste en une fois, mais Avalonia la sauterait à l'arrivée : il ne vaut que dedans.</summary>
    private void SetInside(ItemsControl list, bool inside)
    {
        _insideList = inside;
        KeyboardNavigation.SetTabNavigation(list, inside ? KeyboardNavigationMode.Once : KeyboardNavigationMode.Continue);
    }

    /// <summary>Donne le clavier à la première ligne qui a un bouton, en partant de <paramref name="index"/>.</summary>
    private bool FocusFrom(int index, int step, bool last, NavigationMethod method)
    {
        for (; List is { } list && index >= 0 && index < list.ItemCount; index += step)
        {
            // Les lignes n'ont pas toutes la même hauteur : la position visée est une estimation, à reprendre si la ligne n'y est pas.
            for (var attempt = 0; attempt < 5 && (attempt == 0 || list.ContainerFromIndex(index) is null); attempt++)
            {
                list.ScrollIntoView(index);
                list.UpdateLayout();
            }

            if (list.ContainerFromIndex(index) is { } row && Buttons(row) is { Count: > 0 } buttons)
            {
                SetInside(list, true); // En défilant, l'ancienne ligne a pu perdre le clavier : ce n'est pas une nouvelle arrivée.
                return (last ? buttons[^1] : buttons[0]).Focus(method);
            }
        }

        return false;
    }

    private static List<Button> Buttons(Control row) =>
        [.. row.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Focusable)];

    private void OnStageChanged(object? sender, AppItem item) => Dispatcher.UIThread.Post(
        () =>
        {
            if (Row(item) is not { } row)
            {
                return; // Ligne hors de l'écran : la page ne saute pas.
            }

            if (item.IsConfirming)
            {
                row.BringIntoView();
            }

            // Le bouton utilisé vient de disparaître : le clavier reprend sur la commande utile de l'étape. Pour la
            // confirmation, c'est « Annuler » : la touche Entrée appuyée deux fois ne désinstalle rien.
            if (item.IsConfirming || HasLostFocus())
            {
                Focus(row, item.Stage switch
                {
                    UninstallStage.Confirm => ["Cancel"],
                    UninstallStage.Open or UninstallStage.Elsewhere => ["CheckNow"],
                    UninstallStage.Kept => ["Retry"],
                    UninstallStage.InWindows => ["InWindows"],
                    _ => ["Ask", "AskWindows"],
                });
            }
        },
        DispatcherPriority.Loaded);

    private void OnRemoving(object? sender, AppItem item)
    {
        if (Apps?.Rows is { } rows && rows.IndexOf(item) is >= 0 and var index && Row(item) is not null && HasLostFocus()
            && (rows.ElementAtOrDefault(index + 1) ?? rows.ElementAtOrDefault(index - 1)) is { } next && Row(next) is { } row)
        {
            Focus(row, ["Ask", "AskWindows"]);
        }
    }

    private Control? Row(AppItem item) => List?.ContainerFromItem(item);

    private bool HasLostFocus() => _window?.FocusManager?.GetFocusedElement() is not Control { IsEffectivelyVisible: true } focused || focused is TopLevel;

    private static void Focus(Control row, string[] names) =>
        row.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => names.Contains(b.Name) && b.IsEffectivelyVisible)?.Focus();

    private void OnScalingChanged(object? sender, EventArgs e) =>
        Apps?.SetIconSize((int)Math.Round(IconSide * (_window?.RenderScaling ?? 1)));
}
