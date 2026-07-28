using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace AppTun.WinUI.Controls;

/// <summary>
/// Keeps a closed combo box from changing selection when the user intends to
/// scroll its containing page. An open drop-down retains native wheel behavior.
/// </summary>
internal sealed class ScrollSafeComboBox : ComboBox
{
    public ScrollSafeComboBox()
    {
        // Some WinUI popup/template paths can retain a transient wait cursor.
        // Keep this input control and its visual descendants on the normal arrow.
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        if (IsDropDownOpen)
        {
            base.OnPointerWheelChanged(e);
        }
        // Do not invoke ComboBox's closed-state wheel handler. Leaving the routed
        // event unhandled lets the containing ScrollViewer process it normally.
    }
}
