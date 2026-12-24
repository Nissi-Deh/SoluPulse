using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.ViewModels;
using SoluPulse.Desktop.Views;

namespace SoluPulse.Desktop;

public sealed partial class App : Application
{
    private MainWindow? _window;
    private MainViewModel? _main;
    private AgentClient? _client;
    private bool _quitting;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // L'application reste dans la zone de notification quand la fenêtre est fermée.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Langue choisie dans les paramètres : elle s'applique avant la création des fenêtres.
            Loc.Initialize();
            var notifications = new NotificationService();
            notifications.Initialize();
            var client = new AgentClient();
            _client = client;
            _main = new MainViewModel(client, notifications);
            _window = new MainWindow { DataContext = _main };
            _main.BringToFront = ShowWindow;
            _window.Closing += (_, e) =>
            {
                // La croix range la fenêtre ; Windows, lui, doit pouvoir fermer l'application (arrêt du PC, mise à jour).
                if (!_quitting && e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown))
                {
                    e.Cancel = true;
                    _window.Hide();
                }
            };

            var tray = TrayIcon.GetIcons(this)?.FirstOrDefault();
            if (tray is not null)
            {
                tray.Icon = Palette.TrayIcon(Palette.Unknown);
                TranslateMenu(tray.Menu);
                AddProcessorMenu(tray.Menu);
                tray.Clicked += (_, _) => ShowWindow();
                _main.StatusChanged += (_, status) =>
                {
                    tray.Icon = Palette.TrayIcon(status.CriticalAlerts + status.AttentionAlerts == 0 ? Palette.Ok : Palette.ForSeverity(status.WorstSeverity));
                    tray.ToolTipText = Loc.T(status.CriticalAlerts + status.AttentionAlerts == 0
                        ? $"SoluPulse : votre PC va bien ({status.GlobalScore}/100)"
                        : $"SoluPulse : {status.CriticalAlerts + status.AttentionAlerts} alerte(s), score {status.GlobalScore}/100");
                };
            }

            Program.ShowRequested += (_, _) => Dispatcher.UIThread.Post(ShowWindow);
            desktop.Exit += (_, _) =>
            {
                _main.Recovery.Shutdown();
                client.Dispose();
            };
            client.StartWatching();

            var background = desktop.Args?.Contains("--background", StringComparer.OrdinalIgnoreCase) == true;
            if (!background || NotificationService.WasLaunchedByNotification)
            {
                _main.Intro = !NotificationService.WasLaunchedByNotification;
                ShowWindow();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Le menu de l'icône de notification est natif : il ne passe pas par les TextBlock traduits.</summary>
    private static void TranslateMenu(NativeMenu? menu)
    {
        foreach (var item in menu?.Items.OfType<NativeMenuItem>() ?? [])
        {
            item.Header = Loc.T(item.Header ?? "");
        }
    }

    /// <summary>
    /// Sous-menu « Mode du processeur » : passer en mode Jeu avant de jouer sans ouvrir la fenêtre.
    /// La coche suit le mode réel, relu à chaque ouverture du menu.
    /// </summary>
    private void AddProcessorMenu(NativeMenu? menu)
    {
        if (menu is null)
        {
            return;
        }

        var modes = new NativeMenu();
        var item = new NativeMenuItem(Loc.T("Mode du processeur")) { Menu = modes };
        menu.Items.Insert(2, item);
        menu.Opening += (_, _) => _ = RefreshProcessorMenuAsync(modes, item);
    }

    private async Task RefreshProcessorMenuAsync(NativeMenu modes, NativeMenuItem item)
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            var reply = await _client.Api.GetProcessorModeAsync(AgentClient.Empty, deadline: DateTime.UtcNow.AddSeconds(5));
            Dispatcher.UIThread.Post(() => FillProcessorMenu(modes, item, reply));
        }
        catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or HttpRequestException)
        {
            Dispatcher.UIThread.Post(() => item.IsEnabled = false);
        }
    }

    private void FillProcessorMenu(NativeMenu modes, NativeMenuItem item, Contracts.ProcessorModeReply reply)
    {
        item.IsEnabled = reply.Supported;
        modes.Items.Clear();
        foreach (var mode in reply.Modes)
        {
            var entry = new NativeMenuItem(Loc.T(mode.Label))
            {
                ToggleType = NativeMenuItemToggleType.Radio,
                IsChecked = mode.Id == reply.Mode,
            };
            var id = mode.Id;
            entry.Click += async (_, _) =>
            {
                try
                {
                    var result = await _client!.Api.SetProcessorModeAsync(new Contracts.ProcessorModeRequest { Mode = id });
                    FillProcessorMenu(modes, item, result);
                }
                catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or HttpRequestException)
                {
                    // Le service ne répond pas : la coche reste sur le mode précédent.
                }
            };
            modes.Items.Add(entry);
        }
    }

    private void ShowWindow()
    {
        if (_window is null)
        {
            return;
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
        _ = _main?.CurrentPage.RefreshAsync();
    }

    private void OnTrayOpen(object? sender, EventArgs e) => ShowWindow();

    private void OnTrayDiagnostic(object? sender, EventArgs e)
    {
        if (_main is not null)
        {
            _main.Intro = false; // L'utilisateur a demandé une action précise.
        }

        ShowWindow();
        _ = _main?.RunDiagnosticCommand.ExecuteAsync(null);
    }

    private void OnTrayQuit(object? sender, EventArgs e)
    {
        _quitting = true;
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
