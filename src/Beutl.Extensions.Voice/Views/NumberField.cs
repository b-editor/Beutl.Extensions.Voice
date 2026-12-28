using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;

namespace Beutl.Extensions.Voice.Views;

/// <summary>
/// A number as a field of Beutl's property panel: its name inside, and a drag anywhere on it changes the number.
/// XAML cannot bind the value of Beutl's generic editors, so <see cref="Number"/> stands for it here and stays between
/// the limits.
/// </summary>
public sealed class NumberField : NumberSliderEditor<double>
{
    public static readonly StyledProperty<double> NumberProperty =
        AvaloniaProperty.Register<NumberField, double>(nameof(Number), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>How much one step of a drag or of the wheel changes the number.</summary>
    public static readonly StyledProperty<double> StepProperty =
        AvaloniaProperty.Register<NumberField, double>(nameof(Step), 1);

    private bool _showing;

    public NumberField()
    {
        EditorStyle = PropertyEditorStyle.Field;
        Bind(ThemeProperty, this.GetResourceObservable("NumberSliderFieldEditorTheme"));
        ValueChanged += (_, _) => TakeValue();
        ValueConfirmed += (_, _) => TakeValue();
    }

    public double Number
    {
        get => GetValue(NumberProperty);
        set => SetValue(NumberProperty, value);
    }

    public double Step
    {
        get => GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NumberProperty)
        {
            Value = Number;
        }
        else if (change.Property == StepProperty)
        {
            SmallChange = Step;
            LargeChange = Step * 10;
        }
        else if (change.Property == NumberFormatProperty)
        {
            // A new editor says "0" in no format, and writes its text again only for another value.
            Value = Number + 1;
            Value = Number;
        }
        else if (change.Property == HeaderProperty)
        {
            // A name of its own stays. One taken from the header changes with it, as for another engine.
            string? name = AutomationProperties.GetName(this);
            if (name == null || name == change.GetOldValue<string?>())
                AutomationProperties.SetName(this, Header);
        }
    }

    private void TakeValue()
    {
        if (_showing)
            return;

        _showing = true;
        try
        {
            Number = Math.Clamp(Value, Minimum, Math.Max(Minimum, Maximum));
            // What was typed or dragged beyond a limit is not taken, and neither is what the source turned down.
            Value = Number;
        }
        finally
        {
            _showing = false;
        }
    }
}
