using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class FilesView : UserControl
{
    private string _currentDir = "/sdcard";
    private string? _clipPath;
    private bool _clipIsCut;
    private bool _loadedOnce;
    private bool _isLoading;
    private string? _lastSerial;
    private readonly List<string> _history = [];
    private int _historyIndex = -1;

    public FilesView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ColumnWidthPersistence.Restore(FilesListView, "FilesView", Vm);
            if (Vm != null)
            {
                _lastSerial = Vm.SelectedDevice?.Serial;
                Vm.PropertyChanged -= Vm_PropertyChanged;
                Vm.PropertyChanged += Vm_PropertyChanged;
            }
            UpdateActionButtons();
        };
        Unloaded += (_, _) =>
        {
            if (Vm != null)
                Vm.PropertyChanged -= Vm_PropertyChanged;
        };
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible && Vm != null && !Vm.IsFlashing && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb &&
                (FilesListView.ItemsSource == null || !_loadedOnce))
            {
                _loadedOnce = true;
                await LoadDirectoryAsync(_currentDir);
            }
            UpdateActionButtons();
        };
        UseSuCheck.Click += async (_, _) => await LoadDirectoryAsync(_currentDir);
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (Vm == null || e.PropertyName != nameof(MainViewModel.SelectedDevice))
            return;

        var newSerial = Vm.SelectedDevice?.Serial;
        if (string.Equals(_lastSerial, newSerial, StringComparison.OrdinalIgnoreCase))
            return;

        _lastSerial = newSerial;
        _loadedOnce = false;
        _history.Clear();
        _historyIndex = -1;
        FilesListView.ItemsSource = null;
        UpdateActionButtons();

        if (IsVisible && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb)
        {
            _loadedOnce = true;
            await LoadDirectoryAsync("/sdcard");
        }
    }

    public void SaveColumnWidths() => ColumnWidthPersistence.Save(FilesListView, "FilesView", Vm);

    private void UpdateActionButtons()
    {
        bool connected = Vm != null && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb;
        int selCount = FilesListView?.SelectedItems.Count ?? 0;

        NewFolderBtn.IsEnabled = connected;
        CopyBtn.IsEnabled = connected && selCount == 1;
        CutBtn.IsEnabled = connected && selCount == 1;
        PasteBtn.IsEnabled = connected && !string.IsNullOrEmpty(_clipPath);
        RenameBtn.IsEnabled = connected && selCount == 1;
        ExportBtn.IsEnabled = connected && selCount >= 1;
        ChmodBtn.IsEnabled = connected && selCount == 1;
        DeleteBtn.IsEnabled = connected && selCount >= 1;
    }

    private async Task LoadDirectoryAsync(string path, bool pushHistory = true)
    {
        if (Vm == null || Vm.CurrentDeviceMode != DeviceConnectionMode.Adb || _isLoading)
            return;

        _isLoading = true;
        try
        {
            _currentDir = AdbFilesService.NormalizeRemotePath(path);
            PathBox.Text = _currentDir;

            if (pushHistory)
            {
                if (_historyIndex < _history.Count - 1)
                    _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
                if (_history.Count == 0 || !string.Equals(_history[^1], _currentDir, StringComparison.Ordinal))
                {
                    _history.Add(_currentDir);
                    _historyIndex = _history.Count - 1;
                }
            }

            var (items, err) = await Vm.FilesService.ListDirectoryWithStatusAsync(
                Vm.SelectedDevice?.Serial,
                _currentDir,
                UseSuCheck.IsChecked == true);

            if (items.Count == 0 && UseSuCheck.IsChecked != true &&
                !_currentDir.StartsWith("/sdcard", StringComparison.OrdinalIgnoreCase) &&
                err.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
            {
                if (UiDialog.Show($"无法列出目录 {_currentDir}（需要 Root 权限）。\n是否切换至 Root (su) 模式重试？", "需要 Root 权限", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    UseSuCheck.IsChecked = true;
                    (items, err) = await Vm.FilesService.ListDirectoryWithStatusAsync(Vm.SelectedDevice?.Serial, _currentDir, true);
                }
            }

            FilesListView.ItemsSource = items;
            FilesListView.UnselectAll();

            if (!string.IsNullOrEmpty(err))
                ClipboardText.Text = $"读取失败：{err}";
            else if (string.IsNullOrEmpty(_clipPath))
                ClipboardText.Text = $"共 {items.Count} 项（支持拖入推送 / 拖出拉取）";
        }
        finally
        {
            _isLoading = false;
            UpdateActionButtons();
        }
    }

    private async void GoUp_Click(object sender, RoutedEventArgs e)
        => await LoadDirectoryAsync(AdbFilesService.GetParentRemotePath(_currentDir));

    private async void Go_Click(object sender, RoutedEventArgs e)
        => await LoadDirectoryAsync(PathBox.Text);

    private async void Refresh_Click(object sender, RoutedEventArgs e)
        => await LoadDirectoryAsync(_currentDir, pushHistory: false);

    private async void FilesView_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1 && _historyIndex > 0)
        {
            e.Handled = true;
            _historyIndex--;
            ClipboardText.Text = $"已后退至：{_history[_historyIndex]}";
            await LoadDirectoryAsync(_history[_historyIndex], pushHistory: false);
        }
        else if (e.ChangedButton == MouseButton.XButton2 && _historyIndex >= 0 && _historyIndex < _history.Count - 1)
        {
            e.Handled = true;
            _historyIndex++;
            ClipboardText.Text = $"已前进至：{_history[_historyIndex]}";
            await LoadDirectoryAsync(_history[_historyIndex], pushHistory: false);
        }
    }

    private async void FilesListView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (ctrl && e.Key == Key.C)
        {
            e.Handled = true;
            Copy_Click(sender, e);
        }
        else if (ctrl && e.Key == Key.X)
        {
            e.Handled = true;
            Cut_Click(sender, e);
        }
        else if (ctrl && e.Key == Key.V)
        {
            e.Handled = true;
            Paste_Click(sender, e);
        }
        else if (ctrl && e.Key == Key.A)
        {
            e.Handled = true;
            FilesListView.SelectAll();
            ClipboardText.Text = $"已全选 {FilesListView.SelectedItems.Count} 项";
        }
        else if (e.Key == Key.F2)
        {
            e.Handled = true;
            Rename_Click(sender, e);
        }
        else if (e.Key == Key.Delete)
        {
            e.Handled = true;
            Delete_Click(sender, e);
        }
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            ClipboardText.Text = "正在刷新当前目录...";
            await LoadDirectoryAsync(_currentDir, pushHistory: false);
        }
        else if (e.Key == Key.Back)
        {
            e.Handled = true;
            await LoadDirectoryAsync(AdbFilesService.GetParentRemotePath(_currentDir));
        }
        else if (e.Key == Key.Enter && FilesListView.SelectedItem is RemoteFileItem item && item.IsDirectory)
        {
            e.Handled = true;
            await LoadDirectoryAsync(item.FullPath);
        }
    }

    private void FilesListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        FilesContextMenu.Items.Clear();
        bool connected = Vm != null && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb;
        var selected = FilesListView.SelectedItems.Cast<RemoteFileItem>().ToList();
        int count = selected.Count;

        MenuItem Item(string header, Action onClick, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (count == 1)
        {
            var single = selected[0];
            if (single.IsDirectory)
                FilesContextMenu.Items.Add(Item("打开文件夹", () => _ = LoadDirectoryAsync(single.FullPath), connected));
            FilesContextMenu.Items.Add(Item("复制 (Ctrl+C)", () => Copy_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(Item("剪切 (Ctrl+X)", () => Cut_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(Item("重命名 (F2)", () => Rename_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(Item("导出到电脑...", () => Export_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(Item("计算大小", () => _ = CalcSelectedSizeAsync(selected), connected));
            FilesContextMenu.Items.Add(Item("权限 (chmod)...", () => Chmod_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(Item("复制路径", () =>
            {
                Clipboard.SetText(single.FullPath);
                ClipboardText.Text = $"已复制路径：{single.FullPath}";
            }));
            FilesContextMenu.Items.Add(new Separator());
            FilesContextMenu.Items.Add(Item("删除 (Delete)", () => Delete_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(new Separator());
        }
        else if (count > 1)
        {
            FilesContextMenu.Items.Add(Item($"导出选中 {count} 项到电脑...", () => Export_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(Item($"复制 {count} 个路径", () =>
            {
                Clipboard.SetText(string.Join(Environment.NewLine, selected.Select(s => s.FullPath)));
                ClipboardText.Text = $"已复制 {count} 个路径";
            }));
            FilesContextMenu.Items.Add(new Separator());
            FilesContextMenu.Items.Add(Item($"删除选中 {count} 项 (Delete)", () => Delete_Click(sender, new RoutedEventArgs()), connected));
            FilesContextMenu.Items.Add(new Separator());
        }

        FilesContextMenu.Items.Add(Item("新建文件夹", () => NewFolder_Click(sender, new RoutedEventArgs()), connected));
        FilesContextMenu.Items.Add(Item("粘贴 (Ctrl+V)", () => Paste_Click(sender, new RoutedEventArgs()), connected && !string.IsNullOrEmpty(_clipPath)));
        FilesContextMenu.Items.Add(Item("刷新 (F5)", () => _ = LoadDirectoryAsync(_currentDir, pushHistory: false), connected));
    }

    private async void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await LoadDirectoryAsync(PathBox.Text);
    }

    private void FilesListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateActionButtons();

    private async void FilesListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FilesListView.SelectedItem is RemoteFileItem item && item.IsDirectory)
            await LoadDirectoryAsync(item.FullPath);
    }

    private void FilesListView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        if (FindAncestor<ListViewItem>(dep) == null &&
            FindAncestor<ScrollBar>(dep) == null &&
            FindAncestor<GridViewColumnHeader>(dep) == null)
        {
            FilesListView.UnselectAll();
            UpdateActionButtons();
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T target) return target;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void FilesListView_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex AdbPercentRegex =
        new(@"\[\s*(\d{1,3})%\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private void UpdateTransferPercent(string line, string label)
    {
        var m = AdbPercentRegex.Match(line);
        if (m.Success && double.TryParse(m.Groups[1].Value, out var pct))
        {
            Dispatcher.BeginInvoke(() => Vm?.SetManualProgress($"{label} ({pct:F0}%)", pct));
        }
    }

    private async void FilesListView_Drop(object sender, DragEventArgs e)
    {
        if (Vm == null || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        long totalBytes = 0;
        foreach (var f in files)
        {
            try
            {
                if (File.Exists(f)) totalBytes += new FileInfo(f).Length;
                else if (Directory.Exists(f)) totalBytes += Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length);
            }
            catch { }
        }

        var ct = Vm.BeginManualCancellableTask($"推送文件 0/{files.Length}（共 {TempCleaner.FormatBytes(totalBytes)}）");
        long doneBytes = 0;
        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                if (ct.IsCancellationRequested) break;
                var local = files[i];
                long itemBytes = 0;
                try
                {
                    if (File.Exists(local)) itemBytes = new FileInfo(local).Length;
                    else if (Directory.Exists(local)) itemBytes = Directory.EnumerateFiles(local, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length);
                }
                catch { }
                var name = Path.GetFileName(local);
                var pct = totalBytes > 0 ? (doneBytes * 100.0 / totalBytes) : (i * 100.0 / files.Length);
                Vm.SetManualProgress($"推送 {i + 1}/{files.Length}：{name}（{TempCleaner.FormatBytes(itemBytes)}）", pct);
                Vm.AppendLog($"[文件推送 {i + 1}/{files.Length}] {name}（{TempCleaner.FormatBytes(itemBytes)}）→ {_currentDir}");
                await Vm.FilesService.PushAsync(
                    Vm.SelectedDevice?.Serial,
                    local,
                    _currentDir,
                    ct,
                    line => UpdateTransferPercent(line, $"推送 {i + 1}/{files.Length}：{name}"));
                doneBytes += itemBytes;
            }
            Vm.SetManualProgress($"推送完成（{files.Length} 项 · {TempCleaner.FormatBytes(totalBytes)}）", 100);
        }
        finally
        {
            Vm.EndManualTask();
        }
        await LoadDirectoryAsync(_currentDir);
    }

    private async Task CalcSelectedSizeAsync(List<RemoteFileItem> selected)
    {
        if (Vm == null || selected.Count == 0) return;
        bool useSu = UseSuCheck.IsChecked == true;
        var serial = Vm.SelectedDevice?.Serial;
        long total = 0;
        int unknown = 0;
        foreach (var item in selected)
        {
            var sz = await Vm.FilesService.GetRemoteSizeBytesAsync(serial, item.FullPath, useSu);
            if (sz.HasValue) total += sz.Value;
            else unknown++;
        }
        var suffix = unknown > 0 ? $"（另有 {unknown} 项无权限读取）" : string.Empty;
        var msg = selected.Count == 1
            ? $"[大小] {selected[0].Name}：{TempCleaner.FormatBytes(total)}{suffix}"
            : $"[大小] 共 {selected.Count} 项合计：{TempCleaner.FormatBytes(total)}{suffix}";
        ClipboardText.Text = msg.Replace("[大小] ", string.Empty);
        Vm.AppendLog(msg);
    }

    private async void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var name = PromptText("新建文件夹", "请输入文件夹名称：", "NewFolder");
        if (string.IsNullOrWhiteSpace(name)) return;
        await Vm.FilesService.MakeDirectoryAsync(Vm.SelectedDevice?.Serial, AdbFilesService.CombineRemotePath(_currentDir, name), UseSuCheck.IsChecked == true);
        await LoadDirectoryAsync(_currentDir);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (FilesListView.SelectedItem is RemoteFileItem item)
        {
            _clipPath = item.FullPath;
            _clipIsCut = false;
            ClipboardText.Text = $"已复制：{_clipPath}";
            UpdateActionButtons();
        }
    }

    private void Cut_Click(object sender, RoutedEventArgs e)
    {
        if (FilesListView.SelectedItem is RemoteFileItem item)
        {
            _clipPath = item.FullPath;
            _clipIsCut = true;
            ClipboardText.Text = $"已剪切：{_clipPath}";
            UpdateActionButtons();
        }
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || string.IsNullOrEmpty(_clipPath)) return;
        var dst = AdbFilesService.CombineRemotePath(_currentDir, Path.GetFileName(_clipPath.TrimEnd('/')));
        if (_clipIsCut)
        {
            await Vm.FilesService.RenameOrMoveAsync(Vm.SelectedDevice?.Serial, _clipPath, dst, UseSuCheck.IsChecked == true);
            _clipPath = null;
            ClipboardText.Text = "移动完成";
        }
        else
        {
            await Vm.FilesService.CopyAsync(Vm.SelectedDevice?.Serial, _clipPath, dst, UseSuCheck.IsChecked == true);
            ClipboardText.Text = "复制完成";
        }
        await LoadDirectoryAsync(_currentDir);
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || FilesListView.SelectedItem is not RemoteFileItem item) return;
        var newName = PromptText("重命名", $"输入 {item.Name} 的新名称：", item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;
        var dst = AdbFilesService.CombineRemotePath(_currentDir, newName);
        await Vm.FilesService.RenameOrMoveAsync(Vm.SelectedDevice?.Serial, item.FullPath, dst, UseSuCheck.IsChecked == true);
        await LoadDirectoryAsync(_currentDir);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var selected = FilesListView.SelectedItems.Cast<RemoteFileItem>().ToList();
        if (selected.Count == 0) return;

        var dlg = new OpenFolderDialog { Title = $"选择导出目录（共 {selected.Count} 项）" };
        if (dlg.ShowDialog() != true) return;

        var ct = Vm.BeginManualCancellableTask($"导出文件 0/{selected.Count}");
        try
        {
            for (int i = 0; i < selected.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var item = selected[i];
                var pct = i * 100.0 / selected.Count;
                Vm.SetManualProgress($"导出 {i + 1}/{selected.Count}：{item.Name}（{item.SizeText}）", pct);
                Vm.AppendLog($"[文件导出 {i + 1}/{selected.Count}] {item.FullPath}（{item.SizeText}）→ {dlg.FolderName}");
                await Vm.FilesService.PullAsync(
                    Vm.SelectedDevice?.Serial,
                    item.FullPath,
                    Path.Combine(dlg.FolderName, item.Name),
                    ct,
                    line => UpdateTransferPercent(line, $"导出 {i + 1}/{selected.Count}：{item.Name}"));
            }
            Vm.SetManualProgress($"导出完成（{selected.Count} 项）", 100);
        }
        finally
        {
            Vm.EndManualTask();
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var selected = FilesListView.SelectedItems.Cast<RemoteFileItem>().ToList();
        if (selected.Count == 0) return;

        var names = string.Join("、", selected.Select(s => s.Name));
        if (UiDialog.Show($"确定删除以下 {selected.Count} 项？\n{names}", "删除确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        foreach (var item in selected)
            await Vm.FilesService.DeleteAsync(Vm.SelectedDevice?.Serial, item.FullPath, UseSuCheck.IsChecked == true);
        await LoadDirectoryAsync(_currentDir);
    }

    private async void Chmod_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || FilesListView.SelectedItem is not RemoteFileItem item) return;
        var (ok, mode, recursive) = ShowChmodDialog(item.Name, AdbFilesService.PermissionsToOctal(item.Permissions));
        if (!ok) return;
        await Vm.FilesService.ChmodAsync(Vm.SelectedDevice?.Serial, item.FullPath, mode, recursive, UseSuCheck.IsChecked == true);
        await LoadDirectoryAsync(_currentDir);
    }

    private static (bool Ok, string Mode, bool Recursive) ShowChmodDialog(string name, string initialOctal)
    {
        var win = new Window
        {
            Title = $"权限 (chmod) - {name}",
            Width = 340,
            Height = 250,
            Owner = Application.Current?.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };

        int o = initialOctal.Length >= 2 ? initialOctal[1] - '0' : 6;
        int g = initialOctal.Length >= 3 ? initialOctal[2] - '0' : 4;
        int t = initialOctal.Length >= 4 ? initialOctal[3] - '0' : 4;

        var root = new StackPanel { Margin = new Thickness(14) };
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        for (int c = 0; c < 4; c++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int r = 0; r < 4; r++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });

        string[] colHeaders = ["", "读取 (R)", "写入 (W)", "执行 (X)"];
        string[] rowHeaders = ["", "所有者", "用户组", "其他"];
        for (int c = 1; c < 4; c++)
        {
            var tb = new TextBlock { Text = colHeaders[c], HorizontalAlignment = HorizontalAlignment.Center, FontWeight = FontWeights.SemiBold };
            Grid.SetColumn(tb, c); Grid.SetRow(tb, 0); grid.Children.Add(tb);
        }
        for (int r = 1; r < 4; r++)
        {
            var tb = new TextBlock { Text = rowHeaders[r], VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(tb, 0); Grid.SetRow(tb, r); grid.Children.Add(tb);
        }

        CheckBox[,] boxes = new CheckBox[3, 3];
        int[] bits = [o, g, t];
        var octalBox = new TextBox { Width = 80, Text = $"0{o}{g}{t}", Margin = new Thickness(6, 0, 0, 0) };

        void SyncOctal()
        {
            int Calc(int row) => (boxes[row, 0].IsChecked == true ? 4 : 0) + (boxes[row, 1].IsChecked == true ? 2 : 0) + (boxes[row, 2].IsChecked == true ? 1 : 0);
            octalBox.Text = $"0{Calc(0)}{Calc(1)}{Calc(2)}";
        }

        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                int mask = c == 0 ? 4 : (c == 1 ? 2 : 1);
                var cb = new CheckBox { IsChecked = (bits[r] & mask) != 0, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                cb.Click += (_, _) => SyncOctal();
                boxes[r, c] = cb;
                Grid.SetColumn(cb, c + 1); Grid.SetRow(cb, r + 1); grid.Children.Add(cb);
            }
        }
        root.Children.Add(grid);

        var octRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        octRow.Children.Add(new TextBlock { Text = "八进制：", VerticalAlignment = VerticalAlignment.Center });
        octRow.Children.Add(octalBox);
        root.Children.Add(octRow);

        var recCheck = new CheckBox { Content = "递归应用到子目录和文件 (-R)", Margin = new Thickness(0, 0, 0, 12) };
        root.Children.Add(recCheck);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var okBtn = new Button { Content = "应用", Width = 72, Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 72, IsCancel = true };
        okBtn.Click += (_, _) => win.DialogResult = true;
        btnRow.Children.Add(okBtn); btnRow.Children.Add(cancelBtn);
        root.Children.Add(btnRow);

        win.Content = root;
        return win.ShowDialog() == true ? (true, octalBox.Text.Trim(), recCheck.IsChecked == true) : (false, initialOctal, false);
    }

    private static string? PromptText(string title, string label, string defaultValue)
    {
        var win = new Window
        {
            Title = title,
            Width = 340,
            Height = 155,
            Owner = Application.Current?.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        var tb = new TextBox { Text = defaultValue, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(tb);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var okBtn = new Button { Content = "确定", Width = 70, Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 70, IsCancel = true };
        string? res = null;
        okBtn.Click += (_, _) => { res = tb.Text; win.DialogResult = true; };
        btnRow.Children.Add(okBtn); btnRow.Children.Add(cancelBtn);
        panel.Children.Add(btnRow);
        win.Content = panel;
        return win.ShowDialog() == true ? res : null;
    }
}
