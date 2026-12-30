using System.Text;

namespace DroidBox.Core;

/// <summary>
/// Lightweight 2D VT100/ANSI screen buffer for Windows ConPTY output.
/// Correctly handles cursor positioning (CUP), line/screen erases (EL/ED), CR overwrites,
/// backspaces, tab stops, and scrollback — eliminating blank-gap and displaced-typing bugs.
/// </summary>
public sealed class VtBuffer
{
    private char[,] _grid;
    private int _rows;
    private int _cols;
    private int _cursorRow;
    private int _cursorCol;
    private int _savedRow;
    private int _savedCol;
    private readonly List<string> _scrollback = [];
    private const int MaxScrollback = 2000;

    private enum ParseState { Ground, Escape, Csi, Osc, OscEsc }
    private ParseState _state = ParseState.Ground;
    private readonly StringBuilder _paramBuf = new();

    public VtBuffer(int cols = 120, int rows = 32)
    {
        _cols = Math.Max(20, cols);
        _rows = Math.Max(8, rows);
        _grid = new char[_rows, _cols];
        FillBlank();
    }

    public void Resize(int cols, int rows)
    {
        cols = Math.Max(20, cols);
        rows = Math.Max(8, rows);
        if (cols == _cols && rows == _rows)
            return;

        var newGrid = new char[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                newGrid[r, c] = ' ';

        int copyRows = Math.Min(_rows, rows);
        int copyCols = Math.Min(_cols, cols);
        for (int r = 0; r < copyRows; r++)
            for (int c = 0; c < copyCols; c++)
                newGrid[r, c] = _grid[r, c];

        _grid = newGrid;
        _rows = rows;
        _cols = cols;
        _cursorRow = Math.Clamp(_cursorRow, 0, _rows - 1);
        _cursorCol = Math.Clamp(_cursorCol, 0, _cols - 1);
    }

    public void Clear()
    {
        _scrollback.Clear();
        FillBlank();
        _cursorRow = 0;
        _cursorCol = 0;
        _state = ParseState.Ground;
        _paramBuf.Clear();
    }

    public void Write(string chunk)
    {
        foreach (char ch in chunk)
            ProcessChar(ch);
    }

    public string RenderText()
    {
        var sb = new StringBuilder();
        foreach (var line in _scrollback)
            sb.AppendLine(line);

        // Trim trailing completely blank lines below the cursor so the prompt stays compact.
        int lastNonEmpty = _cursorRow;
        for (int r = _rows - 1; r >= _cursorRow; r--)
        {
            if (!IsRowBlank(r))
            {
                lastNonEmpty = r;
                break;
            }
        }

        for (int r = 0; r <= lastNonEmpty; r++)
        {
            int endCol = _cols - 1;
            while (endCol >= 0 && _grid[r, endCol] == ' ')
                endCol--;
            if (r == _cursorRow && endCol < _cursorCol - 1)
                endCol = Math.Min(_cursorCol - 1, _cols - 1);

            for (int c = 0; c <= endCol; c++)
                sb.Append(_grid[r, c]);

            if (r < lastNonEmpty)
                sb.AppendLine();
        }
        return sb.ToString();
    }

    private void ProcessChar(char ch)
    {
        switch (_state)
        {
            case ParseState.Ground:
                if (ch == '\x1B') { _state = ParseState.Escape; }
                else if (ch == '\r') { _cursorCol = 0; }
                else if (ch == '\n') { NewLine(); }
                else if (ch == '\b') { if (_cursorCol > 0) _cursorCol--; }
                else if (ch == '\t') { _cursorCol = Math.Min(_cols - 1, ((_cursorCol / 8) + 1) * 8); }
                else if (ch >= ' ')
                {
                    if (_cursorCol >= _cols)
                    {
                        _cursorCol = 0;
                        NewLine();
                    }
                    _grid[_cursorRow, _cursorCol] = ch;
                    _cursorCol++;
                }
                break;

            case ParseState.Escape:
                if (ch == '[') { _state = ParseState.Csi; _paramBuf.Clear(); }
                else if (ch == ']') { _state = ParseState.Osc; _paramBuf.Clear(); }
                else if (ch == '7') { _savedRow = _cursorRow; _savedCol = _cursorCol; _state = ParseState.Ground; }
                else if (ch == '8') { _cursorRow = _savedRow; _cursorCol = _savedCol; _state = ParseState.Ground; }
                else { _state = ParseState.Ground; }
                break;

            case ParseState.Osc:
                if (ch == '\x07') _state = ParseState.Ground;
                else if (ch == '\x1B') _state = ParseState.OscEsc;
                break;

            case ParseState.OscEsc:
                _state = ch == '\\' ? ParseState.Ground : ParseState.Osc;
                break;

            case ParseState.Csi:
                if (ch >= '@' && ch <= '~')
                {
                    ExecuteCsi(ch, _paramBuf.ToString());
                    _state = ParseState.Ground;
                }
                else
                {
                    _paramBuf.Append(ch);
                }
                break;
        }
    }

    private void ExecuteCsi(char cmd, string paramStr)
    {
        // Ignore DEC private mode toggles like ?25h / ?25l / ?1049h
        if (paramStr.StartsWith('?'))
            return;

        var parts = paramStr.Length == 0
            ? []
            : paramStr.Split(';');

        int P(int idx, int def = 1)
        {
            if (idx < parts.Length && int.TryParse(parts[idx], out int v) && v > 0)
                return v;
            return def;
        }

        int P0(int idx, int def = 0)
        {
            if (idx < parts.Length && int.TryParse(parts[idx], out int v) && v >= 0)
                return v;
            return def;
        }

        switch (cmd)
        {
            case 'H': // Cursor Position (1-indexed)
            case 'f':
                _cursorRow = Math.Clamp(P(0, 1) - 1, 0, _rows - 1);
                _cursorCol = Math.Clamp(P(1, 1) - 1, 0, _cols - 1);
                break;
            case 'A': _cursorRow = Math.Max(0, _cursorRow - P(0, 1)); break;
            case 'B': _cursorRow = Math.Min(_rows - 1, _cursorRow + P(0, 1)); break;
            case 'C': _cursorCol = Math.Min(_cols - 1, _cursorCol + P(0, 1)); break;
            case 'D': _cursorCol = Math.Max(0, _cursorCol - P(0, 1)); break;
            case 'G': _cursorCol = Math.Clamp(P(0, 1) - 1, 0, _cols - 1); break;
            case 'd': _cursorRow = Math.Clamp(P(0, 1) - 1, 0, _rows - 1); break;
            case 's': _savedRow = _cursorRow; _savedCol = _cursorCol; break;
            case 'u': _cursorRow = _savedRow; _cursorCol = _savedCol; break;
            case 'K': // Erase in line
            {
                int mode = P0(0, 0);
                if (mode == 0)
                {
                    for (int c = _cursorCol; c < _cols; c++) _grid[_cursorRow, c] = ' ';
                }
                else if (mode == 1)
                {
                    for (int c = 0; c <= _cursorCol && c < _cols; c++) _grid[_cursorRow, c] = ' ';
                }
                else if (mode == 2)
                {
                    for (int c = 0; c < _cols; c++) _grid[_cursorRow, c] = ' ';
                }
                break;
            }
            case 'J': // Erase in display
            {
                int mode = P0(0, 0);
                if (mode == 2 || mode == 3)
                {
                    FillBlank();
                    if (mode == 3) _scrollback.Clear();
                }
                else if (mode == 0)
                {
                    for (int c = _cursorCol; c < _cols; c++) _grid[_cursorRow, c] = ' ';
                    for (int r = _cursorRow + 1; r < _rows; r++)
                        for (int c = 0; c < _cols; c++) _grid[r, c] = ' ';
                }
                else if (mode == 1)
                {
                    for (int r = 0; r < _cursorRow; r++)
                        for (int c = 0; c < _cols; c++) _grid[r, c] = ' ';
                    for (int c = 0; c <= _cursorCol && c < _cols; c++) _grid[_cursorRow, c] = ' ';
                }
                break;
            }
            case 'X': // Erase N chars from cursor
            {
                int n = P(0, 1);
                for (int c = _cursorCol; c < _cols && c < _cursorCol + n; c++)
                    _grid[_cursorRow, c] = ' ';
                break;
            }
        }
    }

    private void NewLine()
    {
        if (_cursorRow < _rows - 1)
        {
            _cursorRow++;
            return;
        }

        // Scroll top row into scrollback.
        var topLine = ExtractTrimmedRow(0);
        if (_scrollback.Count > 0 || topLine.Length > 0)
        {
            _scrollback.Add(topLine);
            if (_scrollback.Count > MaxScrollback)
                _scrollback.RemoveAt(0);
        }

        for (int r = 0; r < _rows - 1; r++)
            for (int c = 0; c < _cols; c++)
                _grid[r, c] = _grid[r + 1, c];

        for (int c = 0; c < _cols; c++)
            _grid[_rows - 1, c] = ' ';
    }

    private string ExtractTrimmedRow(int row)
    {
        int end = _cols - 1;
        while (end >= 0 && _grid[row, end] == ' ')
            end--;
        if (end < 0) return string.Empty;
        var chars = new char[end + 1];
        for (int c = 0; c <= end; c++)
            chars[c] = _grid[row, c];
        return new string(chars);
    }

    private bool IsRowBlank(int row)
    {
        for (int c = 0; c < _cols; c++)
            if (_grid[row, c] != ' ')
                return false;
        return true;
    }

    private void FillBlank()
    {
        for (int r = 0; r < _rows; r++)
            for (int c = 0; c < _cols; c++)
                _grid[r, c] = ' ';
    }
}
