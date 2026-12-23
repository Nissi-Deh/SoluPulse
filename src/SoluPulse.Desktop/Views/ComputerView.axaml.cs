using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using SoluPulse.Desktop.ViewModels;

namespace SoluPulse.Desktop.Views;

public partial class ComputerView : UserControl
{
    private ComputerViewModel? _model;

    public ComputerView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _model = DataContext as ComputerViewModel;
        _model?.PropertyChanged += OnModelChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _model?.PropertyChanged -= OnModelChanged;
        _model = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Raccourci « Libérer de l'espace » : une fois les fiches lues, celle de l'espace disque est amenée en haut.</summary>
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PageViewModel.Busy) && _model is { Busy: false, OpenOnDiskSpace: true })
        {
            _model.OpenOnDiskSpace = false;
            Dispatcher.UIThread.Post(ShowDiskSpace, DispatcherPriority.Loaded);
        }
    }

    private void ShowDiskSpace()
    {
        var index = _model?.Cards.ToList().FindIndex(c => c.Title == ComponentCards.DiskSpace) ?? -1;
        if (index >= 0 && CardList.ContainerFromIndex(index) is { } card && card.TranslatePoint(default, Scroller) is { } at)
        {
            Scroller.Offset = new Vector(0, Scroller.Offset.Y + at.Y);
        }
    }
}
