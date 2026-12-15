using System.Diagnostics;
using System.Text.Json;

namespace FourOpen.Admin.IntegrationTests;

public sealed class ConsoleTests
{
    [Theory]
    [InlineData("test", 0)]
    [InlineData("private-invalid-password", 1)]
    public async Task DiagnosticConsoleEmitsSafeStructuredLogs(string password, int expectedExit)
    {
        await using var host = new ControlHost();
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                Path.Combine(AppContext.BaseDirectory, "4OpenAdmin.Console.dll"),
                "--user", "observer", "--port", host.Endpoint.Port.ToString(), "--stdin", "--log-level", "debug"
            },
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync($"{password}\nrefresh\ndiagnostics\ndisconnect");
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expectedExit, process.ExitCode);
            var stderr = await errors;
            Assert.DoesNotContain(password, await output + stderr);
            Assert.DoesNotContain("observer", stderr);
            Assert.DoesNotContain("München", stderr);
            Assert.DoesNotContain("\"SessionId\"", await output);
            var logs = stderr.Split('\n').Where(line => line.StartsWith('{'))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToList();
            var id = Assert.Single(logs.Select(item => item.GetProperty("SessionId").GetGuid()).Distinct());
            Assert.Equal("Connecting", logs[0].GetProperty("Event").GetString());
            if (expectedExit == 0)
            {
                Assert.Contains(id.ToString(), await output);
                Assert.Contains("Requests accepted 1", await output);
                Assert.Contains("Log dropped 0 write failures 0", await output);
                Assert.Contains(logs, e => e.GetProperty("Event").GetString() == "RequestSucceeded");
                Assert.Equal("SessionEnded", logs[^1].GetProperty("Event").GetString());
            }
            else
            {
                Assert.Equal("ConnectionFailed", logs[^1].GetProperty("Event").GetString());
                Assert.Equal("AuthenticationFailed", logs[^1].GetProperty("Error").GetString());
                Assert.Contains("AuthenticationFailed: Control refused login.", stderr);
            }
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptedConsoleUsesTypedQueriesAndKeepsRunningAfterDenial(bool elevated)
    {
        await using var host = new ControlHost();
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                Path.Combine(AppContext.BaseDirectory, "4OpenAdmin.Console.dll"),
                "--user", "operator", "--port", host.Endpoint.Port.ToString(), "--stdin"
            },
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        if (!elevated) start.ArgumentList[2] = "observer";
        using var process = Process.Start(start)!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            var command = elevated ? "autostart off\n" : "";
            await process.StandardInput.WriteLineAsync($"test\ngroups\nmachines\npreversions\n{command}services\nrefresh\nevents\n\nmonitor\n\ndisconnect");
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(process.ExitCode == 0, await errors);
            Assert.Contains("Operator", await errors);
            Assert.DoesNotContain("\"SessionId\"", await errors);
            Assert.Equal(1, host.OperatorLogins);
            Assert.Equal(0, host.StatusLogins);
            Assert.Equal(elevated ? 1 : 0, host.Writes);
            if (elevated)
            {
                Assert.Contains("Preversion files: 0", await output);
                Assert.Contains("Observed auto-start: False", await output);
            }
            else Assert.Contains("Preversions require", await errors);
            Assert.Contains("Svet", await output);
            Assert.Contains("Host", await output);
            Assert.Contains("66305", await output);
            Assert.Contains("Running", await output);
            Assert.Contains("Live events", await output);
            Assert.Contains("Monitoring", await output);
            Assert.DoesNotContain("test", await output + await errors);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }
}
