using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || sender is not Button btn || btn.Tag is not string tag)
            return;
        if (Enum.TryParse<AppThemeMode>(tag, out var mode))
            Vm.ThemeMode = mode;
    }

    private void UseOfficialTools_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null)
            Vm.PlatformToolsMode = PlatformToolsMode.Official;
    }

    private void UseCustomTools_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null)
            Vm.PlatformToolsMode = PlatformToolsMode.Custom;
    }

    private void BrowseCustomTools_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFolderDialog
        {
            Title = "选择自定义 platform-tools 目录",
            InitialDirectory = Vm.Paths.CustomPlatformToolsDir
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            Vm.CustomPlatformToolsPath = dlg.FolderName;
            Vm.PlatformToolsMode = PlatformToolsMode.Custom;
            Vm.RefreshPlatformToolOptions();
        }
    }

    private void AuthorLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
        e.Handled = true;
    }
}
