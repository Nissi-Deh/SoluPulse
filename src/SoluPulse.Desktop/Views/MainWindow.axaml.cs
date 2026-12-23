using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using SoluPulse.Desktop.Controls;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel main)
            {
                main.ShowCorrection = ShowCorrectionAsync;
                main.ShowTool = ShowToolAsync;
            }
        };

        // Le réglage « Effets d'animation » de Windows peut avoir changé pendant que SoluPulse était en arrière-plan.
        Motion.Follow(this);
        Opened += (_, _) => Welcome();
        Activated += (_, _) => Motion.Refresh();
        if (this.FindControl<Border>("TitleStrip") is { } strip)
        {
            strip.PointerPressed += OnTitlePressed;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && DataContext is MainViewModel main)
        {
            main.WindowVisible = change.GetNewValue<bool>();
        }
    }

    /// <summary>Le logo s'anime à la première ouverture ; la visite guidée attend qu'il ait laissé la place.</summary>
    private void Welcome()
    {
        if (DataContext is not MainViewModel main)
        {
            return;
        }

        if (main.Intro && this.FindControl<IntroView>("Intro") is { } intro)
        {
            main.Intro = false;
            intro.Play(main.Tour.StartIfFirstTime);
        }
        else
        {
            main.Tour.StartIfFirstTime();
        }
    }

    private void OnTitlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else
        {
            BeginMoveDrag(e);
        }
    }

    private async Task ShowToolAsync(AlertToolViewModel tool)
    {
        Window dialog = tool is RestartViewModel ? new RestartWindow() : new ProgramsWindow();
        dialog.DataContext = tool;
        tool.CloseRequested += (_, _) => dialog.Close();
        var shown = dialog.ShowDialog(this);
        await tool.InitializeAsync();
        await shown;
    }

    private async Task ShowCorrectionAsync(CorrectionViewModel correction)
    {
        if (!IsVisible)
        {
            Show();
        }

        var dialog = new CorrectionWindow { DataContext = correction };
        correction.CloseRequested += (_, _) => dialog.Close();
        dialog.Closing += (_, e) =>
        {
            if (correction.Running)
            {
                e.Cancel = true; // Une correction en cours ne peut pas être abandonnée en fermant la fenêtre.
            }
        };
        dialog.Closed += (_, _) => _ = correction.ReleaseTokenAsync();
        var shown = dialog.ShowDialog(this);
        await correction.InitializeAsync();
        await shown;
    }
}
