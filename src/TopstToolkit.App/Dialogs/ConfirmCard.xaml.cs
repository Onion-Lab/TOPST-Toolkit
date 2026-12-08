using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TopstToolkit.App.Services;

namespace TopstToolkit.App.Dialogs;

/// <summary>The face of a confirm dialog (<see cref="ConfirmRequest"/>): red for something that goes for good, blue otherwise.</summary>
public partial class ConfirmCard : UserControl
{
    public ConfirmCard()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Apply();
    }

    /// <summary>The button that goes ahead ([지우기], [다시 시작]) was pressed.</summary>
    public event EventHandler? Confirmed;

    /// <summary>The button that has the focus when the dialog opens: [취소] when something goes for good.</summary>
    public Button FirstFocus => DataContext is ConfirmRequest { Danger: true } ? CancelButton : ConfirmButton;

    private void Apply()
    {
        if (DataContext is not ConfirmRequest request)
            return;
        ConfirmButton.Style = (Style)FindResource(request.Danger ? "Button.Danger" : "Button.Primary");
        Badge.Background = (Brush)FindResource(request.Danger ? "Brush.Status.DangerBg" : "Brush.Brand.PrimaryTint");
        Mark.Foreground = (Brush)FindResource(request.Danger ? "Brush.Status.Danger" : "Brush.Brand.Primary");
        // Enter answers the safe way when something goes for good
        ConfirmButton.IsDefault = !request.Danger;
        CancelButton.IsDefault = request.Danger;
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => Confirmed?.Invoke(this, EventArgs.Empty);
}
