using System.Diagnostics;
using System.Text;

namespace FourOpen.Admin.IntegrationTests;

public sealed class GameWorldConsoleTests
{
    private static readonly string Example =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Europe.v2.example.yaml")).ReplaceLineEndings("\n");

    private static async Task<(int Exit, string Output, string Error)> CheckFile(string path)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                Path.Combine(AppContext.BaseDirectory, "4OpenAdmin.Console.dll"), "--validate-world", path
            },
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = Process.Start(start)!;
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return (process.ExitCode, await output, await error);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    [Fact]
    public async Task ValidatesTheExampleOfflineWithUtf8BomAndLeavesTheFileUntouched()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "draft world.yaml");
            File.WriteAllText(path, Example.ReplaceLineEndings("\r\n"), new UTF8Encoding(true, true));
            var actual = File.ReadAllBytes(path);
            var result = await CheckFile(path);
            Assert.Equal(0, result.Exit);
            Assert.Empty(result.Error);
            Assert.Contains("GameWorld v2 passed local validation", result.Output);
            Assert.Contains("lab/europe", result.Output);
            Assert.Contains("Channels 1, 2", result.Output);
            Assert.Contains("Hosts 2 to 3", result.Output);
            Assert.Contains("Planner Assisted", result.Output);
            Assert.DoesNotContain("game-database", result.Output);
            Assert.Equal(actual, File.ReadAllBytes(path));
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("secret")]
    [InlineData("v1")]
    [InlineData("invalid utf8")]
    [InlineData("utf16")]
    [InlineData("too many bytes")]
    [InlineData("too many characters")]
    public async Task RejectsUnsafeFilesWithoutEchoingThePathOrContents(string scenario)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "private-path.yaml");
            string yaml = "# private-data\n" + Example;
            byte[]? bytes = scenario switch
            {
                "missing" => null,
                "malformed" => Encoding.UTF8.GetBytes(yaml.Replace("workerThreads: 2", "workerThreads: [private-data")),
                "secret" => Encoding.UTF8.GetBytes(yaml.Replace("game-database", "Host=localhost;Password=private-data")),
                "v1" => Encoding.UTF8.GetBytes(yaml.Replace("4open.io/v2", "4open.io/v1").Replace("GameWorld", "GameInstance")),
                "invalid utf8" => [.. Encoding.UTF8.GetBytes(yaml + "\n# "), 0xff],
                "utf16" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(yaml)],
                "too many bytes" => Encoding.UTF8.GetBytes(yaml.PadRight(262145)),
                "too many characters" => Encoding.UTF8.GetBytes(yaml.PadRight(65537)),
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            if (bytes != null) File.WriteAllBytes(path, bytes);
            var result = await CheckFile(path);
            Assert.Equal(1, result.Exit);
            Assert.Empty(result.Output);
            Assert.Contains("GameWorld", result.Error);
            Assert.DoesNotContain("private-", result.Error);
            if (bytes == null) Assert.False(File.Exists(path));
            else Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void TheLocalEditorCheckUsesUnsavedTextAndPreservesTheUndoHistory()
    {
        var buffer = new YamlBuffer(Example.Replace("baseRevision: 0", "baseRevision: "));
        Assert.True(buffer.Find("baseRevision: "));
        buffer.MoveTo(buffer.Row, buffer.LineEnd - buffer.LineStart);
        buffer.Insert("37");
        var before = (buffer.Text, buffer.Offset);
        Assert.Contains("Base revision 37", YamlConsoleEditor.ValidateWorld(buffer));
        Assert.True(buffer.Dirty);
        Assert.Equal(before, (buffer.Text, buffer.Offset));
        buffer.Undo(false);
        Assert.False(buffer.Dirty);
        Assert.Throws<InvalidDataException>(() => YamlConsoleEditor.ValidateWorld(buffer));
    }
}
