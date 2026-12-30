using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DroidBox.ViewModels;

namespace DroidBox.Views;

public partial class StatusPanelControl : UserControl
{
    private const int MaxDisplayLines = 1500;
    private int _renderedLength;
    private MainViewModel? _vm;

    private static readonly Brush NormalBrush = FreezeBrush("#D4D4D4");
    private static readonly Brush CommandBrush = FreezeBrush("#6CB6FF");
    private static readonly Brush SuccessBrush = FreezeBrush("#7CE38B");
    private static readonly Brush HintBrush = FreezeBrush("#F2CC60");
    private static readonly Brush ErrorBrush = FreezeBrush("#FF7B72");

    public StatusPanelControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncFromViewModel(fullReset: true);
    }

    private static SolidColorBrush FreezeBrush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
            _vm.PropertyChanged -= Vm_PropertyChanged;
        _vm = e.NewValue as MainViewModel;
        if (_vm != null)
            _vm.PropertyChanged += Vm_PropertyChanged;
        SyncFromViewModel(fullReset: true);
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StatusOutput))
            SyncFromViewModel(fullReset: false);
    }

    private void SyncFromViewModel(bool fullReset)
    {
        if (_vm == null) return;
        var text = _vm.StatusOutput ?? string.Empty;

        if (fullReset || text.Length < _renderedLength)
        {
            LogRichBox.Document.Blocks.Clear();
            _renderedLength = 0;
        }

        if (text.Length == _renderedLength)
            return;

        var delta = text[_renderedLength..];
        _renderedLength = text.Length;

        var lines = delta.Split(["\r\n", "\n"], StringSplitOptions.None);
        int count = lines.Length;
        if (count > 0 && lines[^1].Length == 0)
            count--;

        var doc = LogRichBox.Document;
        for (int i = 0; i < count; i++)
        {
            var line = lines[i];
            var p = new Paragraph(new Run(line) { Foreground = ClassifyLine(line) });
            doc.Blocks.Add(p);
        }

        while (doc.Blocks.Count > MaxDisplayLines)
            doc.Blocks.Remove(doc.Blocks.FirstBlock);

        LogRichBox.ScrollToEnd();
    }

    private void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var text = vm.StatusOutput;
        if (string.IsNullOrEmpty(text))
        {
            vm.AppendLog("[提示] 当前没有可导出的日志内容。");
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出控制台日志",
            Filter = "日志文件 (*.log;*.txt)|*.log;*.txt|所有文件 (*.*)|*.*",
            FileName = $"DroidBox-{DateTime.Now:yyyyMMdd-HHmmss}.log"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            System.IO.File.WriteAllText(dlg.FileName, text, new System.Text.UTF8Encoding(false));
            vm.AppendLog($"[完成] 已导出日志至：{dlg.FileName}");
        }
        catch (Exception ex)
        {
            vm.AppendLog($"[失败] 导出日志失败：{ex.Message}");
        }
    }

    private static Brush ClassifyLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return NormalBrush;

        if (line.StartsWith("> ", StringComparison.Ordinal))
            return CommandBrush;

        // Harmless fastboot v33+ probe or Qualcomm newer Firehose buffer-free trace.
        if (line.Contains("fetch:super:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Failed to fetch first 1048576 bytes of super partition", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Trying to free an already freed buffer", StringComparison.OrdinalIgnoreCase))
            return NormalBrush;

        if (line.Contains("[警告]", StringComparison.Ordinal) ||
            line.Contains("[驱动警告]", StringComparison.Ordinal) ||
            line.Contains("[失败]", StringComparison.Ordinal) ||
            line.Contains("失败]", StringComparison.Ordinal) ||
            line.Contains("错误]", StringComparison.Ordinal) ||
            line.Contains("FAILED", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("error:", StringComparison.OrdinalIgnoreCase))
            return ErrorBrush;

        if (line.Contains("[完成] 退出码：0", StringComparison.Ordinal) ||
            line.Contains("[解包完成]", StringComparison.Ordinal) ||
            line.Contains("[安装成功]", StringComparison.Ordinal) ||
            line.Contains("Success", StringComparison.Ordinal))
            return SuccessBrush;

        if (line.Contains("[提示]", StringComparison.Ordinal) ||
            line.Contains("[防砖]", StringComparison.Ordinal) ||
            line.Contains("[防误触]", StringComparison.Ordinal) ||
            line.Contains("[分区过滤]", StringComparison.Ordinal) ||
            line.Contains("[安装引导", StringComparison.Ordinal) ||
            line.Contains("[已终止]", StringComparison.Ordinal))
            return HintBrush;

        return NormalBrush;
    }
}
