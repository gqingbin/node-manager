using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NodeManager2;

public sealed partial class EmptyStateView : UserControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(EmptyStateView), new PropertyMetadata(""));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(EmptyStateView), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(EmptyStateView), new PropertyMetadata(""));
    public static readonly DependencyProperty ActionTextProperty = DependencyProperty.Register(
        nameof(ActionText), typeof(string), typeof(EmptyStateView), new PropertyMetadata("", ActionTextChanged));

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public string ActionText { get => (string)GetValue(ActionTextProperty); set => SetValue(ActionTextProperty, value); }
    public bool IsActionEnabled { get => ActionButton.IsEnabled; set => ActionButton.IsEnabled = value; }
    public event RoutedEventHandler? ActionClick;

    public EmptyStateView() => InitializeComponent();

    private static void ActionTextChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        var view = (EmptyStateView)target;
        view.ActionButton.Visibility = string.IsNullOrWhiteSpace(args.NewValue as string) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ActionButton_Click(object sender, RoutedEventArgs args) => ActionClick?.Invoke(sender, args);
}
