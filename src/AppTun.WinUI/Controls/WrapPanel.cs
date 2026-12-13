using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace AppTun.WinUI.Controls;

/// <summary>
/// Arranges child elements sequentially from left to right and wraps to a new line
/// when the available horizontal width is exceeded.
/// </summary>
internal sealed class WrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty =
        DependencyProperty.Register(
            nameof(HorizontalSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(0d, OnLayoutPropertyChanged));

    public static readonly DependencyProperty VerticalSpacingProperty =
        DependencyProperty.Register(
            nameof(VerticalSpacing),
            typeof(double),
            typeof(WrapPanel),
            new PropertyMetadata(0d, OnLayoutPropertyChanged));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
            panel.InvalidateArrange();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        var childConstraint = new Size(maxWidth, double.PositiveInfinity);
        var currentLineWidth = 0d;
        var currentLineHeight = 0d;
        var totalWidth = 0d;
        var totalHeight = 0d;

        foreach (var child in Children)
        {
            child.Measure(childConstraint);
            var desired = child.DesiredSize;
            var spacing = currentLineWidth > 0 ? HorizontalSpacing : 0d;

            if (currentLineWidth > 0 && currentLineWidth + spacing + desired.Width > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, currentLineWidth);
                totalHeight += currentLineHeight + VerticalSpacing;
                currentLineWidth = desired.Width;
                currentLineHeight = desired.Height;
            }
            else
            {
                currentLineWidth += spacing + desired.Width;
                currentLineHeight = Math.Max(currentLineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, currentLineWidth);
        totalHeight += currentLineHeight;
        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = finalSize.Width;
        var x = 0d;
        var y = 0d;
        var lineHeight = 0d;

        foreach (var child in Children)
        {
            var desired = child.DesiredSize;
            var spacing = x > 0 ? HorizontalSpacing : 0d;

            if (x > 0 && x + spacing + desired.Width > maxWidth)
            {
                x = 0d;
                y += lineHeight + VerticalSpacing;
                lineHeight = 0d;
                spacing = 0d;
            }

            child.Arrange(new Rect(x + spacing, y, desired.Width, desired.Height));
            x += spacing + desired.Width;
            lineHeight = Math.Max(lineHeight, desired.Height);
        }

        return finalSize;
    }
}
