using System.Windows;

namespace OccipLab.Connector.Tray.Controls;

/// <summary>Attached properties the control styles read (Controls.xaml).</summary>
public static class Visuals
{
    /// <summary>True draws a text box with the danger border (a rejected pairing code).</summary>
    public static readonly DependencyProperty HasErrorProperty =
        DependencyProperty.RegisterAttached("HasError", typeof(bool), typeof(Visuals), new PropertyMetadata(false));

    public static bool GetHasError(DependencyObject element) => (bool)element.GetValue(HasErrorProperty);

    public static void SetHasError(DependencyObject element, bool value) => element.SetValue(HasErrorProperty, value);
}
