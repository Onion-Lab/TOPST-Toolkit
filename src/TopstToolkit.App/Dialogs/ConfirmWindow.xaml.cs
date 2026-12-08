using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TopstToolkit.App.Services;

namespace TopstToolkit.App.Dialogs;

/// <summary>
/// Shows a <see cref="ConfirmRequest"/> as a modal dialog over the app's window, which is dimmed meanwhile: yes when the
/// button that goes ahead was pressed, no for [취소], Esc or the window closing.
/// </summary>
public partial class ConfirmWindow : Window
{
    /// <summary>What lies over the window behind the dialog (and over a screen capture of it).</summary>
    public static readonly Brush DimBrush = Frozen(new SolidColorBrush(Color.FromArgb(0x59, 0x0F, 0x17, 0x2A)));

    private AdornerLayer? _layer;
    private Adorner? _dim;

    public ConfirmWindow(ConfirmRequest request, Window? owner)
    {
        InitializeComponent();
        DataContext = request;
        Title = request.Title;
        if (owner is not null)
            Owner = owner;
        else
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Card.Confirmed += (_, _) => DialogResult = true;
        SourceInitialized += (_, _) => Dim(owner);
        Loaded += (_, _) =>
        {
            Card.FirstFocus.Focus();
            Appear();
        };
        Closed += (_, _) => Undim();
    }

    /// <summary>The card comes in softly: from a little lower, fading in.</summary>
    private void Appear()
    {
        var shift = new TranslateTransform(0, 6);
        Card.RenderTransform = shift;
        Card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        shift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void Dim(Window? owner)
    {
        if (owner?.Content is not UIElement root || AdornerLayer.GetAdornerLayer(root) is not { } layer)
            return;
        _dim = new DimAdorner(root);
        layer.Add(_dim);
        _layer = layer;
    }

    private void Undim()
    {
        if (_layer is not null && _dim is not null)
            _layer.Remove(_dim);
        _layer = null;
        _dim = null;
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    /// <summary>A dark veil over the whole window; clicks go nowhere anyway (the dialog is modal).</summary>
    private sealed class DimAdorner : Adorner
    {
        public DimAdorner(UIElement element) : base(element) => IsHitTestVisible = false;

        protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(DimBrush, null, new Rect(AdornedElement.RenderSize));
    }
}
