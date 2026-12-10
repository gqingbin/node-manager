using System.Diagnostics;
using System.Security;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace NodeManager2;

public sealed class ThemeBrushes : DependencyObject
{
    private const string FallbackKey = "TextFillColorPrimaryBrush";
    private static readonly Dictionary<string, SolidColorBrush> Cache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> MissingKeys = new(StringComparer.Ordinal);
    private static readonly UISettings Settings = new();
    private static FrameworkElement? _root;

    public static readonly DependencyProperty TrackThemeProperty = DependencyProperty.RegisterAttached(
        "TrackTheme", typeof(bool), typeof(ThemeBrushes), new PropertyMetadata(false, OnTrackThemeChanged));

    public static bool GetTrackTheme(DependencyObject element) => (bool)element.GetValue(TrackThemeProperty);
    public static void SetTrackTheme(DependencyObject element, bool value) => element.SetValue(TrackThemeProperty, value);

    internal static SolidColorBrush Get(string key)
    {
        if (Cache.TryGetValue(key, out var cached)) return cached;
        var brush = new SolidColorBrush(Resolve(key).Color);
        Cache.Add(key, brush);
        return brush;
    }

    private static SolidColorBrush Resolve(string key)
    {
        if (!Application.Current.Resources.TryGetValue(key, out var value) || value is not SolidColorBrush)
        {
            if (MissingKeys.Add(key)) Log($"Resource '{key}' is missing or is not a SolidColorBrush; using {FallbackKey}.");
            key = FallbackKey;
            if (!Application.Current.Resources.TryGetValue(key, out value) || value is not SolidColorBrush)
                throw new InvalidOperationException($"System resource '{FallbackKey}' is unavailable.");
        }

        // A ThemeResource on an element resolves the root's theme, unlike a dictionary lookup.
        var theme = _root?.ActualTheme ?? (Application.Current.RequestedTheme == ApplicationTheme.Dark
            ? ElementTheme.Dark : ElementTheme.Light);
        var probe = (Border)XamlReader.Load(
            $"<Border xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" RequestedTheme=\"{theme}\" Background=\"{{ThemeResource {SecurityElement.Escape(key)}}}\"/>");
        return probe.Background as SolidColorBrush
            ?? throw new InvalidOperationException($"Resource '{key}' did not resolve to a SolidColorBrush.");
    }

    private static void OnTrackThemeChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement root) return;
        if ((bool)args.NewValue)
        {
            _root = root;
            root.Loaded += OnLoaded;
            root.Unloaded += OnUnloaded;
            root.ActualThemeChanged += OnActualThemeChanged;
            Settings.ColorValuesChanged += OnSystemColorsChanged;
            Refresh();
        }
        else
        {
            Detach(root);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs args) => Refresh();
    private static void OnActualThemeChanged(FrameworkElement sender, object args) => Refresh();
    private static void OnUnloaded(object sender, RoutedEventArgs args) => Detach((FrameworkElement)sender);

    private static void OnSystemColorsChanged(UISettings sender, object args)
    {
        _root?.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Refresh);
    }

    private static void Refresh()
    {
        foreach (var (key, brush) in Cache) brush.Color = Resolve(key).Color;
    }

    private static void Detach(FrameworkElement root)
    {
        root.Loaded -= OnLoaded;
        root.Unloaded -= OnUnloaded;
        root.ActualThemeChanged -= OnActualThemeChanged;
        Settings.ColorValuesChanged -= OnSystemColorsChanged;
        if (ReferenceEquals(_root, root)) _root = null;
    }

    private static void Log(string message)
    {
        Trace.TraceWarning($"ThemeBrushes: {message}");
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NodeManager", "dev-clean", "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "node-manager.log"),
                $"{DateTimeOffset.Now:O} ThemeBrushes: {message}{Environment.NewLine}");
        }
        catch (IOException exception) { Trace.TraceWarning(exception.Message); }
        catch (UnauthorizedAccessException exception) { Trace.TraceWarning(exception.Message); }
    }
}
