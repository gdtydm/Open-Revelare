using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenRevelare.Gui.Controls;

public sealed class ResettableSlider : Slider
{
    public static readonly StyledProperty<double> DefaultValueProperty =
        AvaloniaProperty.Register<ResettableSlider, double>(nameof(DefaultValue));

    public double DefaultValue
    {
        get => GetValue(DefaultValueProperty);
        set => SetValue(DefaultValueProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(Slider);

    public ResettableSlider() =>
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2 || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // Handle the second press before a track button or thumb can take the pointer.
        e.Handled = true;
        SetCurrentValue(ValueProperty, Math.Clamp(DefaultValue, Minimum, Maximum));
    }
}
