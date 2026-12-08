using System.Windows;
using System.Windows.Controls;

namespace TopstToolkit.App.Controls;

/// <summary>
/// Shows its child only where there is room for all of it, and nothing otherwise: a side note at the end of a row
/// ("640×640으로 줄여서 보내요") that a narrow window would cut to "64…".
/// </summary>
public sealed class WholeOrNothing : Decorator
{
    private bool _fits;

    public WholeOrNothing() => ClipToBounds = true;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not { } child)
            return default;
        child.Measure(new Size(double.PositiveInfinity, constraint.Height));
        var wanted = child.DesiredSize;
        _fits = wanted.Width <= constraint.Width;
        return _fits ? wanted : default;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        // without room the child gets no place at all: it is cut away whole, not in the middle of a word
        Child?.Arrange(_fits ? new Rect(arrangeSize) : default);
        return arrangeSize;
    }
}
