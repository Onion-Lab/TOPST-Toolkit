using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TopstToolkit.App.Controls;

/// <summary>
/// Lets the mouse wheel go on to the page around a scroller that only moves sideways (a code box whose longest line
/// does not fit a narrow window). A ScrollViewer takes every turn of the wheel for itself, also when it has nowhere to
/// go up or down: without this the page would stand still while the pointer is over the box.
/// </summary>
public static class WheelPass
{
    public static readonly DependencyProperty ToParentProperty = DependencyProperty.RegisterAttached(
        "ToParent", typeof(bool), typeof(WheelPass), new PropertyMetadata(false, OnToParentChanged));

    public static bool GetToParent(DependencyObject element) => (bool)element.GetValue(ToParentProperty);
    public static void SetToParent(DependencyObject element, bool value) => element.SetValue(ToParentProperty, value);

    private static void OnToParentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement element)
            return;
        element.PreviewMouseWheel -= OnPreviewMouseWheel;
        if (e.NewValue is true)
            element.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not UIElement element || VisualTreeHelper.GetParent(element) is not UIElement parent)
            return;
        e.Handled = true;       // not for the scroller itself
        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = element });
    }
}
