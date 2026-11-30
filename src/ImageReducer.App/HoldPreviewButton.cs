using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ImageReducer.App;

internal sealed class HoldPreviewButton : Button
{
    private IPointer? _heldPointer;
    private Key _heldKey;

    public event Action<bool>? HoldingChanged;

    private bool IsHolding => _heldPointer is not null || _heldKey != Key.None;

    protected override Type StyleKeyOverride => typeof(Button);

    public void StopHolding()
    {
        if (!IsHolding) return;
        var pointer = _heldPointer;
        _heldPointer = null;
        _heldKey = Key.None;
        if (pointer?.Captured == this) pointer.Capture(null);
        PseudoClasses.Set(":pressed", false);
        HoldingChanged?.Invoke(false);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            base.OnPointerPressed(e);
            return;
        }

        e.Handled = true;
        if (IsHolding || !IsEffectivelyEnabled) return;
        e.Pointer.Capture(this);
        if (e.Pointer.Captured != this) return;
        _heldPointer = e.Pointer;
        BeginHolding();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer == _heldPointer && e.Pointer.Type == PointerType.Mouse &&
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            StopHolding();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.Pointer == _heldPointer && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            StopHolding();
        }
        else base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer == _heldPointer) StopHolding();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter))
        {
            base.OnKeyDown(e);
            return;
        }

        e.Handled = true;
        if (IsHolding || !IsFocused || !IsEffectivelyEnabled) return;
        _heldKey = e.Key;
        BeginHolding();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter))
        {
            base.OnKeyUp(e);
            return;
        }

        e.Handled = true;
        if (e.Key == _heldKey) StopHolding();
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        StopHolding();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopHolding();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        PseudoClasses.Set(":pressed", IsHolding);
    }

    private void BeginHolding()
    {
        PseudoClasses.Set(":pressed", true);
        HoldingChanged?.Invoke(true);
    }
}
