using System.Windows;
using System.Windows.Controls;

namespace DroidBox;

/// <summary>
/// Attached property marking a GridViewColumn as fixed-width so ColumnWidthPersistence
/// skips saving/restoring it and users cannot resize it.
/// </summary>
public static class FixedColumnBehavior
{
    public static readonly DependencyProperty IsFixedProperty =
        DependencyProperty.RegisterAttached(
            "IsFixed",
            typeof(bool),
            typeof(FixedColumnBehavior),
            new PropertyMetadata(false));

    public static bool GetIsFixed(DependencyObject obj) => (bool)obj.GetValue(IsFixedProperty);
    public static void SetIsFixed(DependencyObject obj, bool value) => obj.SetValue(IsFixedProperty, value);
}
