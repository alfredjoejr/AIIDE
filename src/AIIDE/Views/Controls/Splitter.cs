using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AIIDE.Views.Controls;

public sealed partial class Splitter : Grid
{
    public Orientation Orientation { get; set; } = Orientation.Vertical;
    public event Action<double>? DragDelta;

    private bool _dragging;
    private double _last;

    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush AccentBrush = new(Color.FromArgb(255, 0, 120, 212));

    public Splitter()
    {
        Background = TransparentBrush;
        Loaded += (_, _) => ProtectedCursor = InputSystemCursor.Create(
            Orientation == Orientation.Vertical
                ? InputSystemCursorShape.SizeWestEast
                : InputSystemCursorShape.SizeNorthSouth);
        PointerEntered += (_, _) => Background = AccentBrush;
        PointerExited += (_, _) =>
        {
            if (!_dragging)
            {
                Background = TransparentBrush;
            }
        };
        PointerPressed += (_, e) =>
        {
            _dragging = CapturePointer(e.Pointer);
            _last = GetPosition(e);
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (!_dragging)
            {
                return;
            }
            var current = GetPosition(e);
            DragDelta?.Invoke(current - _last);
            _last = current;
            e.Handled = true;
        };
        PointerReleased += (_, e) =>
        {
            _dragging = false;
            ReleasePointerCapture(e.Pointer);
            Background = TransparentBrush;
        };
        PointerCaptureLost += (_, _) =>
        {
            _dragging = false;
            Background = TransparentBrush;
        };
    }

    private double GetPosition(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(null).Position;
        return Orientation == Orientation.Vertical ? point.X : point.Y;
    }
}
