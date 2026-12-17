namespace FourOpen.Admin.IntegrationTests;

public sealed class YamlEditorTests
{
    private static ConsoleKeyInfo Key(ConsoleKey key, bool shift = false) => new('\0', key, shift, false, false);

    [Fact]
    public void IndentationFindUndoAndCutPreserveOtherLines()
    {
        var buffer = new YamlBuffer("spec:\n  services: []");
        buffer.Key(Key(ConsoleKey.End), 10);
        buffer.Key(Key(ConsoleKey.Enter), 10);
        Assert.Equal(2, buffer.Column);
        buffer.Insert("groups: []");
        Assert.Equal("spec:\n  groups: []\n  services: []", buffer.Text);
        Assert.True(buffer.Find("services"));
        Assert.Equal(2, buffer.Row);
        Assert.Equal(2, buffer.Column);
        buffer.Key(new ConsoleKeyInfo('\u000b', ConsoleKey.K, false, false, true), 10);
        Assert.Equal("spec:\n  groups: []\n", buffer.Text);
        buffer.Undo(false);
        Assert.True(buffer.Dirty);
        buffer.Undo(false);
        buffer.Undo(false);
        Assert.False(buffer.Dirty);
        buffer.Undo(true);
        buffer.Key(Key(ConsoleKey.Tab, true), 10);
        Assert.Equal("spec:\n\n  services: []", buffer.Text);
    }

    [Fact]
    public void LocalWritePreservesWindowsNewlinesAndChecksForExternalEdits()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "draft.yaml");
            File.WriteAllText(path, "# původní\r\nkind: GameInstance\r\n");
            var file = new YamlDraftFile(path);
            var buffer = new YamlBuffer(file.Read());
            buffer.Insert("# draft\n");
            file.Save(buffer.Text);
            Assert.StartsWith("# draft\r\n# původní\r\n", File.ReadAllText(path));
            File.WriteAllText(path, "# concurrently changed");
            Assert.Throws<IOException>(() => file.Save(buffer.Text));
            Assert.Equal("# concurrently changed", File.ReadAllText(path));
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void FileLimitsAndSurrogatePairs()
    {
        var buffer = new YamlBuffer("🐧\nsecond");
        buffer.Key(Key(ConsoleKey.RightArrow), 10);
        Assert.Equal(2, buffer.Offset);
        buffer.Key(Key(ConsoleKey.Backspace), 10);
        Assert.Equal("\nsecond", buffer.Text);
        Assert.Throws<InvalidDataException>(() => buffer.Insert(new string('x', 65536)));
        Assert.Equal("\nsecond", buffer.Text);
        buffer.MoveTo(10000, 0);
        Assert.Equal(1, buffer.Row);
    }
}
