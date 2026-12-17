using System.Runtime.CompilerServices;
using System.Text;

[assembly: InternalsVisibleTo("4OpenAdmin.IntegrationTests")]

internal sealed class YamlBuffer
{
    private readonly List<(string Text, int Offset)> _undo = [], _redo = [];
    private string _saved;
    internal string Text { get; private set; }
    internal int Offset { get; private set; }
    internal bool Dirty => _saved != Text;
    internal int LineStart => Offset == 0 ? 0 : Text.LastIndexOf('\n', Offset - 1) + 1;
    internal int LineEnd => Text.IndexOf('\n', Offset) is var i && i >= 0 ? i : Text.Length;
    internal int Column => Offset - LineStart;
    internal int Row => Text.AsSpan(0, Offset).Count('\n');

    internal YamlBuffer(string text)
    {
        _saved = Text = text.ReplaceLineEndings("\n");
        if (Text.Length > 65536 || Text.Contains('\0')) throw new InvalidDataException("Expected a YAML file up to 65536 characters.");
    }

    internal void Saved() => _saved = Text;

    private void Replace(int start, int end, string value)
    {
        if (Text.Length - end + start + value.Length > 65536) throw new InvalidDataException("Manifest exceeds 65536 characters.");
        if (start == end && value == "") return;
        _undo.Add((Text, Offset));
        if (_undo.Count > 128) _undo.RemoveAt(0);
        _redo.Clear();
        Text = string.Concat(Text.AsSpan(0, start), value, Text.AsSpan(end));
        Offset = start + value.Length;
    }

    internal void Insert(string value) => Replace(Offset, Offset, value);

    internal void Undo(bool redo)
    {
        var from = redo ? _redo : _undo;
        if (from.Count == 0) return;
        (redo ? _undo : _redo).Add((Text, Offset));
        (Text, Offset) = from[^1];
        from.RemoveAt(from.Count - 1);
    }

    internal void MoveTo(int row, int column)
    {
        Offset = 0;
        for (int i = 0; i < row && LineEnd < Text.Length; i++) Offset = LineEnd + 1;
        Offset = Math.Min(Offset + Math.Max(0, column), LineEnd);
        if (Offset < Text.Length && char.IsLowSurrogate(Text[Offset])) Offset++;
    }

    internal bool Find(string value)
    {
        if (value.Length == 0 || Text.Length == 0) return false;
        int index = Text.IndexOf(value, Math.Min(Offset + 1, Text.Length), StringComparison.OrdinalIgnoreCase);
        if (index < 0) index = Text.IndexOf(value, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return false;
        Offset = index;
        return true;
    }

    internal void Key(ConsoleKeyInfo key, int page, bool paste = false)
    {
        bool ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        int previous = Offset == 0 ? 0 : Offset - (char.IsLowSurrogate(Text[Offset - 1]) && Offset > 1 ? 2 : 1);
        int next = Offset == Text.Length ? Offset : Offset + (char.IsSurrogatePair(Text, Offset) ? 2 : 1);
        switch (key.Key)
        {
            case ConsoleKey.Z when ctrl: Undo(false); break;
            case ConsoleKey.Y when ctrl: Undo(true); break;
            case ConsoleKey.K when ctrl:
                Replace(LineStart, Math.Min(Text.Length, LineEnd + 1), "");
                break;
            case ConsoleKey.Home: Offset = ctrl ? 0 : LineStart; break;
            case ConsoleKey.End: Offset = ctrl ? Text.Length : LineEnd; break;
            case ConsoleKey.LeftArrow: Offset = previous; break;
            case ConsoleKey.RightArrow: Offset = next; break;
            case ConsoleKey.UpArrow: MoveTo(Row - 1, Column); break;
            case ConsoleKey.DownArrow: MoveTo(Row + 1, Column); break;
            case ConsoleKey.PageUp: MoveTo(Row - page, Column); break;
            case ConsoleKey.PageDown: MoveTo(Row + page, Column); break;
            case ConsoleKey.Delete: Replace(Offset, next, ""); break;
            case ConsoleKey.Backspace: Replace(previous, Offset, ""); break;
            case ConsoleKey.Tab when key.Modifiers.HasFlag(ConsoleModifiers.Shift):
                int remove = Math.Min(2, Text.AsSpan(LineStart, LineEnd - LineStart).Length -
                    Text.AsSpan(LineStart, LineEnd - LineStart).TrimStart(' ').Length);
                int column = Column;
                Replace(LineStart, LineStart + remove, "");
                Offset = Math.Min(LineEnd, LineStart + Math.Max(0, column - remove));
                break;
            case ConsoleKey.Tab: Insert("  "); break;
            case ConsoleKey.Enter:
                var prefix = Text[LineStart..Offset];
                var indentation = paste ? 0 : prefix.Length - prefix.TrimStart(' ').Length + (prefix.TrimEnd().EndsWith(':') ? 2 : 0);
                Insert("\n" + new string(' ', indentation));
                break;
            default:
                if (!char.IsControl(key.KeyChar)) Insert(key.KeyChar.ToString());
                break;
        }
    }
}

internal sealed class YamlDraftFile(string path)
{
    internal string PathName { get; } = Path.GetFullPath(path);
    private string? _original;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string ReadWorld(string path)
    {
        var file = new FileInfo(path);
        long length = file.Exists && file.LinkTarget == null ? file.Length : 0;
        if (length is < 1 or > 262144)
            throw new InvalidDataException("Expected a regular UTF-8 GameWorld file up to 256 KiB.");
        using var stream = file.OpenRead();
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("GameWorld file changed while reading.");
        var content = bytes.AsSpan();
        if (content.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
        return Utf8.GetString(content);
    }

    internal string Read(bool world = false)
    {
        var file = new FileInfo(PathName);
        if (file.LinkTarget != null || file.Exists && file.Length > 262144)
            throw new InvalidDataException("Select a regular YAML file up to 256 KiB.");
        _original = !file.Exists ? null : !world ? File.ReadAllText(PathName, Utf8) :
            file.Length == 0 ? "" : ReadWorld(PathName);
        return _original ?? "";
    }

    internal void Save(string text)
    {
        var temp = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var value = _original?.Contains("\r\n") == true ? text.ReplaceLineEndings("\r\n") : text;
        try
        {
            var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(Utf8.GetBytes(value));
                stream.Flush(true);
            }
            if (new FileInfo(PathName).LinkTarget != null ||
                (File.Exists(PathName) ? File.ReadAllText(PathName, Utf8) : null) != _original)
                throw new IOException("File changed outside this editor. Save a copy with F3.");
            if (!OperatingSystem.IsWindows() && _original != null) File.SetUnixFileMode(temp, File.GetUnixFileMode(PathName));
            File.Move(temp, PathName, overwrite: _original != null);
            _original = value;
        }
        finally { File.Delete(temp); }
    }
}
