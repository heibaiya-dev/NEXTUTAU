using Avalonia.Controls;
using Avalonia.Input;

namespace OpenUtau.App.Controls {
    internal static class ParameterSliderGesture {
        // Opt in only on numeric faders. Zero is distinct from clearing an override.
        public static bool TryZero(Slider slider, PointerPressedEventArgs args) {
            if (args.ClickCount != 2 || args.Pointer.Type != PointerType.Mouse ||
                    args.KeyModifiers != KeyModifiers.None || slider.Minimum > 0 || slider.Maximum < 0 ||
                    args.GetCurrentPoint(slider).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) {
                return false;
            }
            args.Handled = true;
            slider.SetCurrentValue(Slider.ValueProperty, 0d);
            return true;
        }
    }
}
