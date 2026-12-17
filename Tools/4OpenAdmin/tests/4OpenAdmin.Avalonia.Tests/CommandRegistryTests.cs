using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace FourOpen.Admin.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public void CommandRegistryHasOneCategoryAndExecutableExamplesForEveryCommand()
    {
        var registry = CommandRegistry.Default;
        Assert.Equal(30, registry.Entries.Length);
        Assert.Equal(7, CommandSection.All.Length);
        Assert.Same(registry.Find("help"), registry.Find("COMMANDS"));
        foreach (var group in registry.Entries.GroupBy(d => d.Category.Name))
            Assert.Single(group.Select(d => d.Category.Section).Distinct());
        foreach (var d in registry.Entries)
        {
            Assert.Same(d, registry.Find(d.Name));
            Assert.Contains(d.Category.Section, CommandSection.All);
            Assert.NotNull(d.Execute);
            Assert.NotEmpty(d.Description);
            Assert.Equal(d.Options.Length, d.Options.Select(o => o.Key).Distinct().Count());
            Assert.Equal(d.Name, TerminalCommand.Parse("help " + d.Name, out _)!.Argument);
            foreach (var example in d.Examples)
                Assert.Same(d, TerminalCommand.Parse(example, out _)?.Definition);
        }
        var first = registry.Entries[0];
        Assert.Throws<ArgumentException>(() => new CommandRegistry([.. registry.Entries, first with { Name = "MONITOR" }]));
        Assert.Throws<ArgumentException>(() => new CommandRegistry([.. registry.Entries, first with { Name = "commands" }]));
        Assert.Throws<ArgumentException>(() => new CommandRegistry([.. registry.Entries, first with
        {
            Name = "duplicate-category", Category = new(CommandSection.Game, first.Category.Name)
        }]));
    }

    [Fact]
    public void CommandRegistryHelpGrammarPreservesTheGameGroupAndRejectsCombinedFilters()
    {
        Assert.Equal("Lapiris", TerminalCommand.Parse("monitor --group Lapiris", out _)!.Group);
        Assert.Equal("cpu usage", TerminalCommand.Parse("HELP --FIND \"cpu usage\"", out _)!.HelpValue);
        Assert.Equal("compact", TerminalCommand.Parse("commands", out _)!.HelpOption);
        foreach (var invalid in new[] { "help --group lapiris", "help --section", "help --category",
            "help --all --sections", "help --find --all", "help --find \"  \"", "help --category services --all",
            "help --section game extra", "help status --all", "commands --section game", "help --all --all",
            "help --category --section", "help --find map 02", "help --categories extra", "status --section monitoring" })
            Assert.Null(TerminalCommand.Parse(invalid, out _));
    }

    private static async Task<string> HelpOutput(Workspace vm, string line)
    {
        await vm.ExecuteTerminal("clear");
        await vm.ExecuteTerminal(line);
        return string.Join("\n", vm.Output.Events.Where(e => e.Response).Select(e => e.Message));
    }

    [AvaloniaFact]
    public async Task CommandRegistryHelpFiltersSectionsCategoriesDescriptionsKeywordsAndPermissions()
    {
        var session = new DomainSession();
        var vm = PanelWorkspace();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var root = await HelpOutput(vm, "help");
            Assert.Contains("MONITORING", root);
            Assert.Contains("GAME", root);
            Assert.DoesNotContain("SECURITY", root);
            Assert.DoesNotContain("MANAGEMENT", root);
            Assert.Contains("TERMINAL", await HelpOutput(vm, "help --sections"));
            Assert.Contains("infrastructure", await HelpOutput(vm, "help --categories"));
            Assert.Contains("GAME / POPULATION", await HelpOutput(vm, "help --section GAME"));
            var list = await HelpOutput(vm, "help --category Infrastructure");
            Assert.Contains("cpu", list);
            Assert.DoesNotContain("latency", list);
            Assert.Contains("memory", await HelpOutput(vm, "help --find RAM"));
            Assert.Contains("latency", await HelpOutput(vm, "help --find \"response times\""));
            Assert.Contains("infrastructure", await HelpOutput(vm, "help --find infra"));
            Assert.Contains("No matching", await HelpOutput(vm, "help --section security"));
            Assert.Contains("No matching", await HelpOutput(vm, "help --category unknown"));
            Assert.Contains("No matching", await HelpOutput(vm, "help --find restart"));
            Assert.Contains("No matching", await HelpOutput(vm, "help restart"));
            Assert.Contains("cpu", await HelpOutput(vm, "commands"));
            Assert.DoesNotContain("restart", await HelpOutput(vm, "help --all"));
            Assert.Equal(0, session.Measurements);
            session.Permissions = ["services.read"];
            await vm.Tick();
            Assert.DoesNotContain("cpu", vm.QuickHelpText);
            Assert.DoesNotContain("cpu", await HelpOutput(vm, "help --all"));
            Assert.DoesNotContain("infrastructure", await HelpOutput(vm, "help monitor"));
            Assert.Contains("No matching", await HelpOutput(vm, "help --find ram"));
            Assert.Contains("No matching", await HelpOutput(vm, "help --category infrastructure"));
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task CommandRegistryCompletionTracksPermissionsAndDisabledActionsDuringCycling()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            var output = vm.Output;
            output.Input = "help --section ma";
            vm.CompleteTerminal();
            Assert.Equal("help --section management", output.Input);
            output.Input = "help --category con";
            vm.CompleteTerminal();
            Assert.Equal("help --category control", output.Input);
            output.Input = "help --category ";
            vm.CompleteTerminal(-1);
            Assert.Equal("help --category history", output.Input);
            vm.CompleteTerminal();
            Assert.Equal("help --category live", output.Input);
            output.Input = "restart wo";
            vm.CompleteTerminal();
            Assert.Equal("restart world 01", output.Input);
            session.Online = false;
            vm.CompleteTerminal();
            Assert.Equal("restart wo", output.Input);
            Assert.Contains("No match", output.Completion);
            var disabled = await HelpOutput(vm, "help --category control");
            Assert.Contains("Unavailable · Offline", disabled);
            await vm.ExecuteTerminal("restart map 02");
            Assert.Null(session.Reviewed);
            session.Online = true;
            session.Permissions = ["services.read"];
            await vm.Tick();
            output.Input = "help --category con";
            vm.CompleteTerminal();
            Assert.Contains("No match", output.Completion);
            Assert.DoesNotContain("restart", await HelpOutput(vm, "help --section management"));
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task CommandRegistryBrowsingDuringPreviewNeitherCancelsNorSubmits()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            var code = vm.TerminalCode;
            Assert.NotNull(code);
            foreach (var line in new[] { "help", "help --all", "help --sections", "help --categories",
                "help --section management", "help --category confirmation", "help --find restart",
                "help restart", "help confirm", "commands" })
            {
                await vm.ExecuteTerminal(line);
                Assert.Equal(code, vm.TerminalCode);
                Assert.Equal(0, session.Submissions);
            }
            await vm.ExecuteTerminal("confirm " + code);
            Assert.Equal(1, session.Submissions);
            Assert.DoesNotContain(code, await HelpOutput(vm, "history"));
        }
        finally { await vm.Close(); }
    }

    [AvaloniaFact]
    public async Task CommandRegistryRefreshesQuickHelpAndRevokesPreviewBeforeTheNextTick()
    {
        var vm = PanelWorkspace();
        var session = PanelSession();
        await vm.Attach(session);
        vm.StartHome();
        try
        {
            await vm.ExecuteTerminal("restart map 02");
            var code = vm.TerminalCode;
            Assert.NotNull(code);
            vm.Output.Input = "help --se";
            vm.RefreshQuickHelp();
            Assert.Contains("confirm", vm.QuickHelpText);
            Assert.Equal("help --se", vm.Output.Input);
            session.Permissions = ["services.read"];
            vm.RefreshQuickHelp();
            Assert.DoesNotContain("confirm", vm.QuickHelpText);
            Assert.DoesNotContain("restart", vm.QuickHelpText);
            Assert.Null(vm.TerminalCode);
            await vm.ExecuteTerminal("confirm " + code);
            Assert.Equal(0, session.Submissions);
        }
        finally { await vm.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(860)]
    [InlineData(1200)]
    public async Task CommandRegistryRendersHelp(int width)
    {
        var vm = PanelWorkspace();
        await vm.Attach(PanelSession());
        vm.StartHome();
        var window = new MainWindow(vm) { Width = width, Height = width == 860 ? 650 : 800 };
        window.Show();
        try
        {
            foreach (var (line, state, expected) in new[]
            {
                ("help", "sections", "MONITORING"), ("help --section management", "management", "MANAGEMENT / CONTROL"),
                ("help restart", "detail", "restart <service>"), ("help --find restart", "search", "restarts")
            })
            {
                Assert.Contains(expected, await HelpOutput(vm, line));
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                Render(window, $"console-registry-{state}-{width}");
            }
        }
        finally { window.Close(); await vm.Close(); }
    }
}
