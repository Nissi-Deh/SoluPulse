using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SoluPulse.Desktop.Services;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Views;

public sealed partial class RecoveryView : UserControl
{
    public RecoveryView()
    {
        AvaloniaXamlLoader.Load(this);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is RecoveryViewModel recovery)
            {
                recovery.PickFolder = PickFolderAsync;
            }
        };

        // Toute la ligne se coche, pas seulement la case. En « tunnel », avant que la liste n'utilise la touche.
        if (this.FindControl<ListBox>("FileList") is { } files)
        {
            files.Tapped += (_, e) => Toggle((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext);
            files.AddHandler(KeyDownEvent, OnFileKey, RoutingStrategies.Tunnel);
            files.PropertyChanged += (_, e) =>
            {
                // Un autre filtre donne une autre liste : on la lit depuis le début.
                if (e.Property == ItemsControl.ItemsSourceProperty && files.Scroll is { } scroll)
                {
                    scroll.Offset = default;
                }
            };
        }
    }

    private RecoveryViewModel? Recovery => DataContext as RecoveryViewModel;

    // La page est recréée à chaque visite, pas son modèle : sans désabonnement, les anciennes resteraient en mémoire.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Recovery is { } recovery)
        {
            recovery.PropertyChanged += OnRecoveryChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Recovery is { } recovery)
        {
            recovery.PropertyChanged -= OnRecoveryChanged;
        }
    }

    /// <summary>Changer d'étape cache le bouton qui avait le focus : au clavier, on reprend sur la commande utile de l'étape suivante.</summary>
    private void OnRecoveryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(RecoveryViewModel.Stage) or nameof(RecoveryViewModel.HasShareQuestion)) || !IsKeyboardFocusWithin)
        {
            return;
        }

        var target = Recovery?.Stage switch
        {
            RecoveryStage.Choose => "SourceList",
            RecoveryStage.Searching => "StopScan",
            RecoveryStage.Pick when Recovery.HasShareQuestion => "OtherFolder",
            RecoveryStage.Pick => "SearchBox",
            RecoveryStage.Copying => "StopCopy",
            _ when Recovery is { CanRetry: true } => "RetryCopy",
            _ => "OpenCopies",
        };
        Dispatcher.UIThread.Post(() => this.FindControl<Control>(target)?.Focus(), DispatcherPriority.Loaded);
    }

    private void Toggle(object? row)
    {
        if (row is DeletedFileRow file)
        {
            Recovery?.Toggle(file);
        }
    }

    private void OnFileKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            Toggle((sender as ListBox)?.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            Recovery?.TickAllCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async Task<string?> PickFolderAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { StorageProvider: { CanPickFolder: true } storage })
        {
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("Où copier les fichiers ? Choisissez un autre disque ou une autre clé"),
        });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath() ?? "";
    }
}
