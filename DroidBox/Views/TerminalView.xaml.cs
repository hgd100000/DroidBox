using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DroidBox.Core;
using DroidBox.ViewModels;

namespace DroidBox.Views;

public partial class TerminalView : UserControl
{
    private ConPtySession? _session;
    private VtBuffer _vt = new(120, 32);
    private string _currentWorkingDir = string.Empty;
    private bool _clearingIme;
    private readonly DispatcherTimer _cursorTimer;
    private bool _cursorVisible = true;
    private string _lastScreenText = string.Empty;

    public TerminalView()
    {
        InitializeComponent();
        _cursorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _cursorTimer.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            _cursorVisible = !_cursorVisible;
            RenderTerminal();
        };
        _cursorTimer.Start();
        IsVisibleChanged += TerminalView_IsVisibleChanged;
    }

    private void RenderTerminal()
    {
        var display = (_cursorVisible && ImeHost.IsFocused) ? _lastScreenText + "▋" : _lastScreenText;
        OutputBox.Text = display;
        OutputBox.CaretIndex = display.Length;
        OutputBox.ScrollToEnd();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void FocusIme()
    {
        Dispatcher.BeginInvoke(() =>
        {
            ImeHost.Focus();
            Keyboard.Focus(ImeHost);
        });
    }

    private void TerminalView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && Vm != null)
        {
            var desiredDir = Vm.ActivePlatformToolsDir;
            if (_session == null || !_session.IsRunning ||
                !string.Equals(_currentWorkingDir, desiredDir, StringComparison.OrdinalIgnoreCase))
            {
                StartSession(desiredDir);
            }
            FocusIme();
        }
    }

    public async void StartSession(string workingDir)
    {
        StopSession();
        _currentWorkingDir = workingDir;
        var (cols, rows) = ComputeGridSize();
        _vt = new VtBuffer(cols, rows);
        OutputBox.Clear();

        bool autoAdbShell = Vm?.CurrentDeviceMode == DeviceConnectionMode.Adb;
        var serial = Vm?.SelectedDevice?.Serial;

        WorkingDirText.Text = autoAdbShell
            ? $"工作目录：{workingDir}（已检测到 ADB，自动进入 adb shell，输入 exit 返回 cmd）"
            : $"工作目录：{workingDir}（可直接输入 fastboot / adb 命令，无需 .\\ 前缀）";

        try
        {
            var session = new ConPtySession();
            session.OutputReceived += OnPtyOutput;
            session.Exited += OnPtyExited;
            session.Start(workingDir, cols, rows, Vm?.Paths.OfficialPlatformToolsDir);
            _session = session;

            if (autoAdbShell)
            {
                await Task.Delay(350);
                if (_session == session && session.IsRunning)
                {
                    var shellCmd = string.IsNullOrWhiteSpace(serial)
                        ? "adb shell\r"
                        : $"adb -s {serial} shell\r";
                    session.SendText(shellCmd);
                }
            }
        }
        catch (Exception ex)
        {
            _vt.Write($"[终端启动失败] {ex.Message}\r\n");
            OutputBox.Text = _vt.RenderText();
        }
    }

    public void StopSession()
    {
        if (_session != null)
        {
            _session.OutputReceived -= OnPtyOutput;
            _session.Exited -= OnPtyExited;
            _session.Dispose();
            _session = null;
        }
    }

    private void OnPtyOutput(string chunk)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _vt.Write(chunk);
            _lastScreenText = _vt.RenderText();
            _cursorVisible = true;
            RenderTerminal();
        });
    }

    private void OnPtyExited()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _vt.Write("\r\n[终端会话已结束]\r\n");
            _lastScreenText = _vt.RenderText();
            RenderTerminal();
        });
    }

    private void SendRaw(string text)
    {
        if (_session == null || !_session.IsRunning)
        {
            if (Vm != null) StartSession(Vm.ActivePlatformToolsDir);
            return;
        }
        _session.SendText(text);
    }

    private void PasteNormalized(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        SendRaw(text.Replace("\r\n", "\r").Replace('\n', '\r'));
    }

    private void OutputBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Only focus hidden IME host if the user is not highlighting text to copy.
        if (string.IsNullOrEmpty(OutputBox.SelectedText))
            FocusIme();
    }

    private void ImeHost_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_clearingIme) return;
        // Skip intermediate IME composition characters — only send committed text.
        if (InputMethod.Current?.ImeState == InputMethodState.On && !string.IsNullOrEmpty(ImeHost.Text))
        {
            var committed = ImeHost.Text;
            _clearingIme = true;
            ImeHost.Clear();
            _clearingIme = false;
            PasteNormalized(committed);
            return;
        }

        if (!string.IsNullOrEmpty(ImeHost.Text))
        {
            var text = ImeHost.Text;
            _clearingIme = true;
            ImeHost.Clear();
            _clearingIme = false;
            PasteNormalized(text);
        }
    }

    private void ImeHost_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_session == null || !_session.IsRunning)
            return;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.C)
            {
                if (!string.IsNullOrEmpty(OutputBox.SelectedText))
                {
                    Clipboard.SetText(OutputBox.SelectedText);
                }
                else
                {
                    _session.SendCtrlC();
                }
                e.Handled = true;
                return;
            }
            if (e.Key == Key.V)
            {
                if (Clipboard.ContainsText())
                    PasteNormalized(Clipboard.GetText());
                e.Handled = true;
                return;
            }
            if (e.Key == Key.D) { SendRaw("\x04"); e.Handled = true; return; }
            if (e.Key == Key.Z) { SendRaw("\x1A"); e.Handled = true; return; }
        }

        switch (e.Key)
        {
            case Key.Enter: SendRaw("\r"); e.Handled = true; break;
            case Key.Tab: SendRaw("\t"); e.Handled = true; break;
            case Key.Back: SendRaw("\b"); e.Handled = true; break;
            case Key.Delete: SendRaw("\x1B[3~"); e.Handled = true; break;
            case Key.Up: SendRaw("\x1B[A"); e.Handled = true; break;
            case Key.Down: SendRaw("\x1B[B"); e.Handled = true; break;
            case Key.Right: SendRaw("\x1B[C"); e.Handled = true; break;
            case Key.Left: SendRaw("\x1B[D"); e.Handled = true; break;
            case Key.Home: SendRaw("\x1B[H"); e.Handled = true; break;
            case Key.End: SendRaw("\x1B[F"); e.Handled = true; break;
            case Key.Escape: SendRaw("\x1B"); e.Handled = true; break;
        }
    }

    private void OutputBox_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.Text) || e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OutputBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.Text))
        {
            PasteNormalized(e.Data.GetData(DataFormats.Text) as string ?? string.Empty);
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                var first = files[0];
                var ext = Path.GetExtension(first).ToLowerInvariant();
                if (ext is ".txt" or ".bat" or ".cmd" or ".sh")
                {
                    try { PasteNormalized(File.ReadAllText(first)); } catch { }
                }
                else
                {
                    SendRaw($"\"{first}\"");
                }
            }
            e.Handled = true;
        }
        FocusIme();
    }

    private void OutputBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_session != null && _session.IsRunning)
        {
            var (cols, rows) = ComputeGridSize();
            _vt.Resize(cols, rows);
            _session.Resize(cols, rows);
        }
    }

    private (short Cols, short Rows) ComputeGridSize()
    {
        double w = OutputBox.ActualWidth > 100 ? OutputBox.ActualWidth - 24 : 960;
        double h = OutputBox.ActualHeight > 80 ? OutputBox.ActualHeight - 20 : 480;
        short cols = (short)Math.Clamp((int)(w / 7.5), 60, 240);
        short rows = (short)Math.Clamp((int)(h / 16.5), 16, 80);
        return (cols, rows);
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (Clipboard.ContainsText())
            PasteNormalized(Clipboard.GetText());
        FocusIme();
    }

    private void CtrlC_Click(object sender, RoutedEventArgs e)
    {
        _session?.SendCtrlC();
        FocusIme();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _vt.Clear();
        SendRaw("\r");
        FocusIme();
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(OutputBox.Text))
            Clipboard.SetText(OutputBox.Text);
        FocusIme();
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null)
            StartSession(Vm.ActivePlatformToolsDir);
        FocusIme();
    }
}
