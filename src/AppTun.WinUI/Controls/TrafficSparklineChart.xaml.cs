using AppTun.Core.Monitoring;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace AppTun.WinUI.Controls;

/// <summary>
/// Renders a rolling 60-second dual-series throughput chart for download and upload rates.
/// </summary>
internal sealed partial class TrafficSparklineChart : UserControl
{
    private const int WindowSlotCount = 60;
    private const double MinimumScaleBytesPerSecond = 64 * 1024;
    private const double PlotVerticalPadding = 4;

    public static readonly DependencyProperty RateHistoryProperty =
        DependencyProperty.Register(
            nameof(RateHistory),
            typeof(IReadOnlyList<TrafficRatePoint>),
            typeof(TrafficSparklineChart),
            new PropertyMetadata(Array.Empty<TrafficRatePoint>(), OnRateHistoryChanged));

    public IReadOnlyList<TrafficRatePoint> RateHistory
    {
        get => (IReadOnlyList<TrafficRatePoint>)GetValue(RateHistoryProperty);
        set => SetValue(RateHistoryProperty, value);
    }

    public TrafficSparklineChart()
    {
        InitializeComponent();
    }

    private static void OnRateHistoryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TrafficSparklineChart chart)
            chart.Render();
    }

    private void OnPlotCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        PlotCanvas.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, Math.Max(0, e.NewSize.Width), Math.Max(0, e.NewSize.Height))
        };
        Render();
    }

    private void Render()
    {
        var width = PlotCanvas.ActualWidth;
        var height = PlotCanvas.ActualHeight;
        if (width <= 2 || height <= 2) return;

        var usableTop = PlotVerticalPadding;
        var usableBottom = Math.Max(usableTop + 1, height - 1);
        var usableHeight = usableBottom - usableTop;

        UpdateGridLines(width, usableTop, usableBottom, usableHeight);

        var history = RateHistory ?? [];
        var maxObserved = 0d;
        var count = Math.Min(WindowSlotCount, history.Count);
        var startIndex = history.Count - count;
        for (var i = 0; i < count; i++)
        {
            var point = history[startIndex + i];
            if (point.DownloadBytesPerSecond > maxObserved) maxObserved = point.DownloadBytesPerSecond;
            if (point.UploadBytesPerSecond > maxObserved) maxObserved = point.UploadBytesPerSecond;
        }

        var ceiling = ComputeFriendlyCeiling(maxObserved);
        ScaleTopText.Text = ByteSizeFormatter.FormatRate(ceiling);

        var downloadPoints = new PointCollection();
        var uploadPoints = new PointCollection();
        var downloadAreaPoints = new PointCollection();
        var uploadAreaPoints = new PointCollection();

        var stepX = width / (WindowSlotCount - 1);
        var firstActiveSlot = WindowSlotCount - count;

        downloadAreaPoints.Add(new Point(0, usableBottom));
        uploadAreaPoints.Add(new Point(0, usableBottom));

        for (var slot = 0; slot < WindowSlotCount; slot++)
        {
            var x = slot == WindowSlotCount - 1 ? width : slot * stepX;
            double downRate = 0;
            double upRate = 0;
            if (slot >= firstActiveSlot)
            {
                var sample = history[startIndex + (slot - firstActiveSlot)];
                downRate = Math.Max(0, sample.DownloadBytesPerSecond);
                upRate = Math.Max(0, sample.UploadBytesPerSecond);
            }

            var downY = MapY(downRate, ceiling, usableTop, usableBottom, usableHeight);
            var upY = MapY(upRate, ceiling, usableTop, usableBottom, usableHeight);

            var downPoint = new Point(x, downY);
            var upPoint = new Point(x, upY);
            downloadPoints.Add(downPoint);
            uploadPoints.Add(upPoint);
            downloadAreaPoints.Add(downPoint);
            uploadAreaPoints.Add(upPoint);
        }

        downloadAreaPoints.Add(new Point(width, usableBottom));
        uploadAreaPoints.Add(new Point(width, usableBottom));

        DownloadLine.Points = downloadPoints;
        UploadLine.Points = uploadPoints;
        DownloadArea.Points = downloadAreaPoints;
        UploadArea.Points = uploadAreaPoints;
    }

    private void UpdateGridLines(double width, double usableTop, double usableBottom, double usableHeight)
    {
        SetLine(GridLineTop, width, usableTop);
        SetLine(GridLineMid, width, usableTop + usableHeight * 0.5);
        SetLine(GridLineBottom, width, usableBottom);
    }

    private static void SetLine(Line line, double width, double y)
    {
        line.X1 = 0;
        line.X2 = width;
        line.Y1 = y;
        line.Y2 = y;
    }

    private static double MapY(
        double rate,
        double ceiling,
        double usableTop,
        double usableBottom,
        double usableHeight)
    {
        var ratio = Math.Clamp(rate / ceiling, 0d, 1d);
        return usableBottom - ratio * usableHeight;
    }

    private static double ComputeFriendlyCeiling(double maxObserved)
    {
        var target = Math.Max(MinimumScaleBytesPerSecond, maxObserved * 1.15);
        double unit = 1024;
        while (unit * 1024 <= target)
            unit *= 1024;

        ReadOnlySpan<double> steps = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024];
        foreach (var step in steps)
        {
            var candidate = step * unit;
            if (candidate >= target)
                return candidate;
        }
        return target;
    }
}
