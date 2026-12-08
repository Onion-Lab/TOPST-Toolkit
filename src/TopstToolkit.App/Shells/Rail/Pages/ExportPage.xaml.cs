using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TopstToolkit.App.ViewModels;

namespace TopstToolkit.App.Shells.Rail.Pages;

public partial class ExportPage : UserControl
{
    public ExportPage()
    {
        InitializeComponent();
        // weak: the view model lives as long as its project is open, a page only while it is shown
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ExportViewModel old)
                WeakEventManager<ExportViewModel, EventArgs>.RemoveHandler(old, nameof(ExportViewModel.Exported), OnExported);
            if (e.NewValue is ExportViewModel model)
                WeakEventManager<ExportViewModel, EventArgs>.AddHandler(model, nameof(ExportViewModel.Exported), OnExported);
        };
    }

    /// <summary>
    /// The button stays at the bottom of the page, so what it made may be below what is in sight: the result goes to the
    /// top of the list, with what belongs to it (how a program uses the model) under it.
    /// </summary>
    private void OnExported(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            UpdateLayout();
            Scroller.ScrollToVerticalOffset(Math.Max(0, ResultCard.TranslatePoint(new Point(0, 0), ScrollContent).Y - 3));
        }, DispatcherPriority.Loaded);
}
