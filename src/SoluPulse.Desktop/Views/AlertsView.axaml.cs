using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace SoluPulse.Desktop.Views;

public sealed partial class AlertsView : UserControl
{
    public AlertsView()
    {
        AvaloniaXamlLoader.Load(this);

        // Une autre alerte se lit depuis le début, pas à la hauteur où l'on était dans la précédente.
        if (this.FindControl<ScrollViewer>("Detail") is { } detail && this.FindControl<ListBox>("List") is { } list)
        {
            list.SelectionChanged += (_, _) => detail.Offset = default;
        }
    }
}
