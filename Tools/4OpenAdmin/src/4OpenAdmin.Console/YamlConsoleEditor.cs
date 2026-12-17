using System.Text;
using System.Text.Json.Nodes;
using FourOpen.Admin.Client;
using FourOpen.Game.Configuration;

internal sealed class YamlConsoleEditor(YamlBuffer document, InfrastructureSession? session, CancellationToken token)
{
    private YamlDraftFile? _file;
    private string? _worldSource;
    private GameWorldConsole.Result? _worldResult;
    private int _top, _left;
    private string _message = "YAML   Tab inserts two spaces";
    private string _cut = "", _find = "";
    private bool _exit;
    private static int Width => Math.Max(1, Console.WindowWidth - 1);
    private static int Height => Console.WindowHeight;
    private static int Page => Math.Max(1, Height - 4);
    private const string Reset = "\x1b[0m", Bar = "\x1b[30;106m", Dim = "\x1b[90m", Cyan = "\x1b[96m";
    private static string At(int row, int col = 0) => $"\x1b[{row + 1};{col + 1}H";
    private static string Safe(string s) => string.Concat(s.Select(c => char.IsControl(c) ? ' ' : c));
    private static string Clip(string line, int width) => Safe(line[..Math.Clamp(width, 0, line.Length)]);
    private static bool Ctrl(ConsoleKeyInfo k, char letter) => k.KeyChar == letter - 64 ||
        k.Modifiers.HasFlag(ConsoleModifiers.Control) && (int)k.Key == letter;

    internal static string ValidateWorld(YamlBuffer buffer)
    {
        var world = GameWorldManifest.Read(buffer.Text);
        var placement = world.Spec.Placement;
        return $"""
            GameWorld v2 passed local validation.
            World {world.Metadata.Environment}/{world.Metadata.Name}   Base revision {world.Metadata.BaseRevision}
            Channels {string.Join(", ", world.Spec.Channels)}   Hosts {placement.MinHosts} to {placement.MaxHosts}
            Eligible nodes {placement.EligibleNodes.Length}   Planner {world.Spec.Simulation.Planner.Mode}
            No files saved or sent. Inventory, permissions and dependencies remain unchecked.
            """;
    }

    internal static async Task<int> Open(InfrastructureSession? session, string? source, CancellationToken token,
        bool world = false)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || Environment.GetEnvironmentVariable("TERM") == "dumb")
            throw new InvalidOperationException("The YAML editor requires an interactive terminal.");
        YamlDraftFile? file = null;
        string yaml;
        if (world && source == null)
        {
            yaml = await session!.GameHosts.DraftAsync(token);
            _ = GameWorldManifest.Read(yaml);
        }
        else if (!world && session != null && (source == null || long.TryParse(source, out _)))
            yaml = await session.Request(source == null ? "draft" : "draft?revision=" + long.Parse(source), token);
        else
        {
            file = new YamlDraftFile(source!);
            yaml = file.Read(world);
        }
        var editor = new YamlConsoleEditor(new(yaml), session, token)
        {
            _file = file, _worldSource = world ? yaml : null
        };
        if (world) editor._message = "GameWorld v2 lab. F5 reviews installed host restarts only.";
        var original = Console.TreatControlCAsInput;
        try
        {
            Console.TreatControlCAsInput = true;
            Console.Write("\x1b[?1049h\x1b[2J\x1b[?25h");
            await editor.Run();
        }
        finally
        {
            Console.Write(Reset + "\x1b[?25h\x1b[?1049l");
            Console.TreatControlCAsInput = original;
        }
        if (editor.Operation != null) Console.WriteLine($"Accepted operation {editor.Operation}. Use wait {editor.Operation} to follow it.");
        if (editor._worldResult is { } result)
        {
            Console.WriteLine(result.Text);
            return result.Exit;
        }
        return 0;
    }

    private string? Operation { get; set; }
    private void Paint()
    {
        int w = Width, page = Page, row = document.Row, col = document.Column;
        if (w < 52 || Height < 9)
        {
            Console.Write("\x1b[2J" + At(0) + Clip("Resize to 53 x 9 or larger", w));
            return;
        }
        var lines = document.Text.Split('\n');
        _top = Math.Clamp(_top, Math.Max(0, row - page + 1), row);
        int gutter = Math.Max(4, lines.Length.ToString().Length) + 2;
        _left = Math.Clamp(_left, Math.Max(0, col - (w - gutter) + 1), col);
        var title = (_worldSource == null ? " 4OpenAdmin   YAML   " + (_file?.PathName ?? "GameInstance")
            : " 4OpenAdmin   GameWorld v2   " + (_file?.PathName ?? "Installed draft")) + (document.Dirty ? " *" : "");
        var location = $" {row + 1}/{lines.Length}  Col {col + 1} ";
        var frame = new StringBuilder("\x1b[?25l");
        frame.Append(At(0)).Append(Bar).Append(Clip(title, w - location.Length).PadRight(w - location.Length))
            .Append(location).Append(Reset);
        for (int i = 0; i < page; i++)
        {
            int line = _top + i;
            frame.Append(At(i + 1)).Append("\x1b[2K");
            if (line >= lines.Length) continue;
            frame.Append(line == row ? Cyan : Dim).Append((line + 1).ToString().PadLeft(gutter - 2))
                .Append(_left > 0 ? " ‹" : "  ").Append(Reset);
            string raw = lines[line];
            var visible = Clip(raw[Math.Min(_left, raw.Length)..], w - gutter);
            int separator = visible.IndexOf(':');
            if (raw.TrimStart().StartsWith('#')) frame.Append("\x1b[92m").Append(visible);
            else if (_left == 0 && separator >= 0)
                frame.Append(Cyan).Append(visible[..(separator + 1)]).Append(Reset).Append(visible[(separator + 1)..]);
            else frame.Append(visible);
            frame.Append(Reset);
        }
        frame.Append(At(page + 1)).Append("\x1b[2K\x1b[93m").Append(Clip(_message, w)).Append(Reset);
        void Keys(int y, params (string Key, string Name)[] entries)
        {
            frame.Append(At(y)).Append("\x1b[2K");
            foreach (var (key, name) in entries)
            {
                int width = w / entries.Length - key.Length - 1;
                frame.Append(Bar).Append(key).Append(Reset).Append(' ').Append(Clip(name, width).PadRight(width));
            }
        }
        Keys(page + 2, ("^G", "Help"), ("^O", "Write"), ("^W", "Find"), ("^K", "Cut"), ("^U", "Paste"), ("F4", "V2 check"));
        Keys(page + 3, ("^X", "Exit"), ("F3", "Save as"), ("F7", "Undo"), ("F8", "Redo"),
            _worldSource != null ? ("F5", "Restart") : session != null ? ("F5", "Plan v1") : ("^T", "Go to"));
        frame.Append(At(row - _top + 1, col - _left + gutter)).Append("\x1b[?25h");
        Console.Write(frame.ToString());
    }

    private ConsoleKeyInfo Read()
    {
        token.ThrowIfCancellationRequested();
        return Console.ReadKey(true);
    }

    private string? Prompt(string message, string initial = "")
    {
        var value = initial;
        while (true)
        {
            int limit = Math.Max(1, Width - message.Length - 1);
            Console.Write(At(Height - 3) + "\x1b[2K" + Cyan + Clip(message, Width - 2) + Reset +
                Safe(value[Math.Max(0, value.Length - limit)..]) + "\x1b[?25h");
            var key = Read();
            if (key.Key == ConsoleKey.Escape || Ctrl(key, 'C')) return null;
            if (key.Key == ConsoleKey.Enter) return value;
            if (key.Key == ConsoleKey.Backspace && value.Length != 0) value = value[..^1];
            if (Ctrl(key, 'U')) value = "";
            if (!char.IsControl(key.KeyChar) && value.Length < 4096) value += key.KeyChar;
        }
    }

    private bool Write(bool copy)
    {
        var path = Prompt("Write file  ", copy ? "" : _file?.PathName ?? "");
        if (string.IsNullOrWhiteSpace(path)) { _message = "Cancelled"; return false; }
        var dest = _file;
        if (dest == null || dest.PathName != Path.GetFullPath(path))
        {
            dest = new YamlDraftFile(path);
            if (File.Exists(dest.PathName)) throw new IOException("File already exists. Choose a new filename.");
        }
        dest.Save(document.Text);
        _file = dest;
        document.Saved();
        _message = "Local draft saved. No changes were sent to the server.";
        return true;
    }

    private bool Review(string title, string body, string? code = null)
    {
        int offset = 0;
        var lines = body.ReplaceLineEndings("\n").Split('\n');
        while (true)
        {
            int w = Width, page = Math.Max(1, Height - 3);
            string[] rows = lines.SelectMany(line => Enumerable.Range(0, Math.Max(1, (line.Length + w - 1) / w))
                .Select(i => Clip(line[(i * w)..], w))).ToArray();
            offset = Math.Clamp(offset, 0, Math.Max(0, rows.Length - page));
            var frame = new StringBuilder("\x1b[?25l\x1b[2J");
            frame.Append(At(0)).Append(Bar).Append(Clip(title, w).PadRight(w)).Append(Reset);
            for (int i = 0; i < page && i + offset < rows.Length; i++)
                frame.Append(At(i + 1)).Append(rows[i + offset]);
            var footer = code == null ? "Esc Back" : offset + page < rows.Length ? "Esc Edit   Read to the end" : $"Esc Edit   F6 Confirm {code}";
            frame.Append(At(page + 2)).Append(Cyan).Append(Clip(footer + "   PgUp/PgDn Scroll", w)).Append(Reset);
            Console.Write(frame);
            var key = Read();
            if (key.Key == ConsoleKey.Escape || Ctrl(key, 'X') || Ctrl(key, 'C')) return false;
            if (key.Key == ConsoleKey.UpArrow) offset--;
            if (key.Key == ConsoleKey.DownArrow) offset++;
            if (key.Key == ConsoleKey.PageDown) offset += page;
            if (key.Key == ConsoleKey.PageUp) offset -= page;
            if (code != null && key.Key == ConsoleKey.F6 && offset + page >= rows.Length)
                return Prompt("Enter confirmation code  ") == code;
        }
    }

    // The restart plan is bound to the exact installed YAML, including line endings.
    internal static string WorldText(string source, YamlBuffer buffer) =>
        buffer.Text == source.ReplaceLineEndings("\n") ? source :
        source.Contains("\r\n") ? buffer.Text.ReplaceLineEndings("\r\n") : buffer.Text;

    private async Task PreviewWorld()
    {
        _message = "Checking the installed GameWorld and live inventory...";
        Paint();
        var hosts = session!.GameHosts;
        var plan = await GameWorldConsole.Preview(hosts, WorldText(_worldSource!, document), token);
        if (!Review(" 4OpenAdmin   Game Host restart   No changes applied",
            GameWorldConsole.Describe(plan), plan.Approval![..12]))
        {
            _message = "Plan discarded. Press F5 to preview again.";
            return;
        }
        _message = $"Confirming plan {plan.PlanId:D}...";
        Paint();
        var result = await GameWorldConsole.Confirm(hosts, plan, token);
        if (result.ReviewAgain)
        {
            _message = result.Text + " F5 to preview.";
            return;
        }
        _worldResult = result;
        if (!document.Dirty) _exit = true;
        else
        {
            Review(" 4OpenAdmin   Game Host restart result", result.Text);
            _message = "Local draft still unsaved. Ctrl+O writes it. Ctrl+X exits.";
        }
    }

    private async Task Preview()
    {
        _message = "Validating the manifest and checking inventory...";
        Paint();
        var proposal = await session!.Request("preview", token, true, new { yaml = document.Text });
        var plan = JsonNode.Parse(proposal)!;
        var hash = plan["hash"]!.GetValue<string>();
        if (!Review(" 4OpenAdmin   Plan   No changes applied", InfrastructureConsole.Describe(plan), hash[..12]))
        {
            _message = "Plan discarded. Press F5 to preview again.";
            return;
        }
        try
        {
            var response = await session.Request("confirm/" + hash, token, true);
            Operation = JsonNode.Parse(response)!["operationId"]!.ToString();
        }
        catch (HttpRequestException ex) when (ex.Message.StartsWith("HTTP 409", StringComparison.Ordinal))
        {
            _message = ex.Message;
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _message = "Confirmation response lost. Check status and history before proceeding.";
            return;
        }
        _message = $"Accepted {Operation}. Run wait to follow it.";
        _exit = true;
    }

    private async Task Run()
    {
        while (!_exit)
        {
            Paint();
            int w = Width, h = Height;
            while (!Console.KeyAvailable && w == Width && h == Height) await Task.Delay(45, token);
            if (w != Width || h != Height) continue;
            var key = Read();
            try
            {
                if (Ctrl(key, 'X') || key.Key == ConsoleKey.F10)
                {
                    if (!document.Dirty) break;
                    var answer = Prompt("Write local draft before exit? Y/N or Esc  ");
                    if (answer is "n" or "N" || answer is "y" or "Y" && Write(false)) break;
                }
                else if (Ctrl(key, 'O') || key.Key == ConsoleKey.F2) Write(false);
                else if (key.Key == ConsoleKey.F3) Write(true);
                else if (key.Key == ConsoleKey.F4) Review(" 4OpenAdmin   Local GameWorld v2 check", ValidateWorld(document));
                else if (Ctrl(key, 'G') || key.Key == ConsoleKey.F1)
                    Review(" 4OpenAdmin   YAML editor", """
                        ^ means Ctrl. Use arrows, Home, End, PgUp and PgDn to move.
                        Tab inserts two spaces. Shift+Tab removes indentation.
                        ^W finds text. ^T goes to a line. ^K cuts a line. ^U pastes it.
                        F7 undoes the last change. F8 redoes it.
                        ^O or F2 writes a local file. F3 writes a new copy.
                        F4 checks the current GameWorld v2 text locally, even when connected.
                        It does not save the file or send the text to a server.
                        ^X or F10 leaves the editor. Esc cancels a prompt.

                        """ + (_worldSource != null ? """
                        GameWorld v2 lab
                        F5 reviews a restart of all installed Game Hosts for this exact YAML.
                        Read the full plan. F6 and the displayed code approve the restart.
                        Esc discards the plan. Your local file and installed YAML stay unchanged.
                        """ : """
                        Connected editing of GameInstance v1
                        F5 validates the complete YAML against the live inventory.
                        Review the full plan. F6 and the displayed code submit it.
                        Esc discards the plan and returns to the editor.
                        Applying does not overwrite your local file.
                        """));
                else if (Ctrl(key, 'W'))
                {
                    var value = Prompt("Find  ", _find);
                    if (value != null) _message = document.Find(_find = value) ? "Match" : "No match";
                }
                else if (Ctrl(key, 'T'))
                {
                    if (int.TryParse(Prompt("Go to line  "), out int n) && n > 0) document.MoveTo(n - 1, 0);
                }
                else if (Ctrl(key, 'U')) document.Insert(_cut);
                else if (key.Key is ConsoleKey.F7 or ConsoleKey.F8) document.Undo(key.Key == ConsoleKey.F8);
                else if (key.Key == ConsoleKey.F5)
                {
                    if (_worldSource != null) await PreviewWorld();
                    else if (session != null) await Preview();
                    else _message = "Offline. Use --infrastructure URL edit FILE to preview.";
                }
                else
                {
                    _message = "";
                    if (Ctrl(key, 'K')) _cut = document.Text[document.LineStart..Math.Min(document.LineEnd + 1, document.Text.Length)];
                    document.Key(key, Page, Console.KeyAvailable);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or
                ArgumentException or UnauthorizedAccessException or TaskCanceledException)
            {
                _message = _worldSource == null ? ex.Message : GameWorldConsole.Error(ex);
                var error = System.Text.RegularExpressions.Regex.Match(_message, @"at line (\d+), column (\d+)");
                if (error.Success && int.TryParse(error.Groups[1].Value, out var row) && int.TryParse(error.Groups[2].Value, out var column))
                    document.MoveTo(Math.Max(0, row - 1), Math.Max(0, column - 1));
            }
        }
    }
}
