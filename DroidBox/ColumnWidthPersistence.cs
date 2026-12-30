using System.Windows.Controls;
using DroidBox.ViewModels;

namespace DroidBox;

/// <summary>
/// Saves and restores ListView GridViewColumn widths using AppConfig.ColumnWidths,
/// controlled by the shared RememberWindowSize setting.
/// </summary>
public static class ColumnWidthPersistence
{
    public static void Restore(ListView listView, string prefix, MainViewModel? vm)
    {
        if (vm == null || !vm.Config.RememberWindowSize || listView.View is not GridView gv)
            return;

        for (int i = 0; i < gv.Columns.Count; i++)
        {
            if (FixedColumnBehavior.GetIsFixed(gv.Columns[i]))
                continue;
            var key = $"{prefix}:{i}";
            if (vm.Config.ColumnWidths.TryGetValue(key, out double width) && width >= 20 && width <= 1600)
                gv.Columns[i].Width = width;
        }
    }

    public static void Save(ListView listView, string prefix, MainViewModel? vm)
    {
        if (vm == null || !vm.Config.RememberWindowSize || listView.View is not GridView gv)
            return;

        for (int i = 0; i < gv.Columns.Count; i++)
        {
            if (FixedColumnBehavior.GetIsFixed(gv.Columns[i]))
                continue;
            var w = gv.Columns[i].ActualWidth;
            if (w >= 20 && w <= 1600)
                vm.Config.ColumnWidths[$"{prefix}:{i}"] = Math.Round(w, 1);
        }
    }
}
