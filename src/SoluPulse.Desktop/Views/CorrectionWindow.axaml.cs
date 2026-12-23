using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using SoluPulse.Desktop.Controls;

namespace SoluPulse.Desktop.Views;

public sealed partial class CorrectionWindow : Window
{
    public CorrectionWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Motion.Follow(this);
    }
}
