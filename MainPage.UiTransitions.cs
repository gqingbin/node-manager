using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NodeManager2;

public sealed partial class MainPage
{
    private void InitializeUiTransitions()
    {
        ModuleLayoutRoot.Children.Remove(OverviewContent);
        ModuleLayoutRoot.Children.Remove(SubscriptionPanel);
        ModuleContentHost.Content = OverviewContent;
        OverviewContent.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => ShowVisibleModule(OverviewContent));
        SubscriptionPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => ShowVisibleModule(SubscriptionPanel));
    }

    private void ShowVisibleModule(FrameworkElement panel)
    {
        if (panel.Visibility == Visibility.Visible && !ReferenceEquals(ModuleContentHost.Content, panel))
            ModuleContentHost.Content = panel;
    }
}
