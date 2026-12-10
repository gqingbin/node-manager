using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace NodeManager2;

internal sealed class StatisticsSparkline : DependencyObject
{
    private static readonly ConditionalWeakTable<ShapePath, Queue<double>> Samples = new();

    public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached(
        "Value", typeof(string), typeof(StatisticsSparkline), new PropertyMetadata("", ValueChanged));

    public static string GetValue(DependencyObject target) => (string)target.GetValue(ValueProperty);
    public static void SetValue(DependencyObject target, string value) => target.SetValue(ValueProperty, value);

    private static void ValueChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ShapePath path) return;
        if (!double.TryParse(args.NewValue as string, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            Samples.Remove(path);
            path.Data = null;
            return;
        }

        var samples = Samples.GetOrCreateValue(path);
        samples.Enqueue(value);
        while (samples.Count > 32) samples.Dequeue();
        var values = samples.ToArray();
        var minimum = values.Min();
        var range = Math.Max(1, values.Max() - minimum);
        var figure = new PathFigure { StartPoint = new Windows.Foundation.Point(0, 22 - 20 * (values[0] - minimum) / range) };
        for (var index = 1; index < values.Length; index++)
        {
            figure.Segments.Add(new LineSegment
            {
                Point = new Windows.Foundation.Point(64.0 * index / (values.Length - 1), 22 - 20 * (values[index] - minimum) / range)
            });
        }
        if (values.Length == 1) figure.Segments.Add(new LineSegment { Point = new Windows.Foundation.Point(64, figure.StartPoint.Y) });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        path.Data = geometry;
    }
}
