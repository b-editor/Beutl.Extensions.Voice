using Avalonia;
using Avalonia.Controls;

namespace Beutl.Extensions.Voice.Views;

/// <summary>
/// Lays out fields below each other, two in a row where there is room, with the gaps and the least width of the panel
/// that Beutl's property panel has for them, which the SDK does not include.
/// </summary>
public sealed class FieldsPanel : Panel
{
    // Between two fields, beside and below each other.
    private const double Gap = 8;

    /// <summary>How wide the panel has to be for two fields in a row, which long values need more of.</summary>
    public static readonly StyledProperty<double> MinTwoColumnsWidthProperty =
        AvaloniaProperty.Register<FieldsPanel, double>(nameof(MinTwoColumnsWidth), 300);

    /// <summary>Whether a field takes a row of its own however wide the panel is.</summary>
    public static readonly AttachedProperty<bool> FillsRowProperty =
        AvaloniaProperty.RegisterAttached<FieldsPanel, Control, bool>("FillsRow");

    static FieldsPanel()
    {
        AffectsParentMeasure<FieldsPanel>(FillsRowProperty);
        AffectsMeasure<FieldsPanel>(MinTwoColumnsWidthProperty);
    }

    public double MinTwoColumnsWidth
    {
        get => GetValue(MinTwoColumnsWidthProperty);
        set => SetValue(MinTwoColumnsWidthProperty, value);
    }

    public static bool GetFillsRow(Control control) => control.GetValue(FillsRowProperty);

    public static void SetFillsRow(Control control, bool value) => control.SetValue(FillsRowProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = 0;
        double width = 0;
        foreach (Control[] row in Rows(availableSize.Width))
        {
            double cellWidth = CellWidth(row, availableSize.Width);
            foreach (Control child in row)
            {
                child.Measure(new Size(cellWidth, double.PositiveInfinity));
                width = Math.Max(width, child.DesiredSize.Width);
            }

            height += (height > 0 ? Gap : 0) + row.Max(c => c.DesiredSize.Height);
        }

        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        foreach (Control[] row in Rows(finalSize.Width))
        {
            double cellWidth = CellWidth(row, finalSize.Width);
            double rowHeight = row.Max(c => c.DesiredSize.Height);
            for (int i = 0; i < row.Length; i++)
                row[i].Arrange(new Rect(i * (cellWidth + Gap), y, cellWidth, rowHeight));

            y += rowHeight + Gap;
        }

        return finalSize;
    }

    private static double CellWidth(Control[] row, double width) => row.Length == 2 ? (width - Gap) / 2 : width;

    private IEnumerable<Control[]> Rows(double width)
    {
        bool twoColumns = double.IsFinite(width) && width >= MinTwoColumnsWidth;
        Control? waiting = null;
        foreach (Control child in Children)
        {
            if (!child.IsVisible)
                continue;

            bool shares = twoColumns && !GetFillsRow(child);
            if (waiting != null)
            {
                yield return shares ? [waiting, child] : [waiting];
                waiting = null;
                if (shares)
                    continue;
            }

            if (shares)
                waiting = child;
            else
                yield return [child];
        }

        if (waiting != null)
            yield return [waiting];
    }
}
