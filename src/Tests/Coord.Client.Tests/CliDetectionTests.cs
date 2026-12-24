using System.Net.Http;
using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-654: the npm global prefix is read from npm, not assumed to be %APPDATA%\npm.</summary>
public sealed class CliDetectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cli-detect-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task An_npm_prefix_outside_appdata_is_found()
    {
        var prefix = Path.Combine(_root, "Program Files", "nodejs");
        var command = OperatingSystem.IsWindows() ? "kilo.cmd" : "kilo";
        // npm puts global commands in the prefix on Windows and in <prefix>/bin on Linux and macOS (CB-1624).
        var bin = OperatingSystem.IsWindows() ? prefix : Path.Combine(prefix, "bin");
        Directory.CreateDirectory(bin);
        var path = Path.Combine(bin, command);
        File.WriteAllText(path, "#!/bin/sh\n");

        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName.StartsWith("npm", StringComparison.OrdinalIgnoreCase) ? prefix : "x");
            p.ExitWith(0);
            return p;
        });

        var found = await CliDetection.FindAsync(new KiloCli(), runner, CancellationToken.None);

        found.ShouldContain(i => i.Path == path && i.Source == "npm global");
    }

    [Fact]
    public async Task Goose_is_looked_for_in_local_bin_and_the_git_bash_folder()
    {
        var places = CliDetection.KnownPlaces(new GooseCli());
        places.ShouldContain("~/.local/bin");
        places.ShouldContain("Git Bash goose");

        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.ExitWith(1);
            return p;
        });
        var found = await CliDetection.FindAsync(new GooseCli(), runner, CancellationToken.None);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (File.Exists(Path.Combine(home, ".local", "bin", OperatingSystem.IsWindows() ? "goose.exe" : "goose")))
        {
            found.ShouldContain(i => i.Source == "~/.local/bin");
        }
        else
        {
            found.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Codex_is_found_in_npm_global()
    {
        var places = CliDetection.KnownPlaces(new CodexCli());
        places.ShouldContain("npm global");

        var prefix = Path.Combine(_root, "codex-npm-prefix");
        var bin = OperatingSystem.IsWindows() ? prefix : Path.Combine(prefix, "bin");
        Directory.CreateDirectory(bin);
        var name = OperatingSystem.IsWindows() ? "codex.cmd" : "codex";
        var path = Path.Combine(bin, name);
        File.WriteAllText(path, "#!/bin/sh\n");
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName.StartsWith("npm", StringComparison.OrdinalIgnoreCase) ? prefix : "x");
            p.ExitWith(0);
            return p;
        });

        var found = await CliDetection.FindAsync(new CodexCli(), runner, CancellationToken.None);

        found.ShouldContain(i => i.Path == path && i.Source == "npm global");
    }

    [Fact]
    public async Task OpenCode_is_found_in_npm_global_and_its_installer_folder()
    {
        var places = CliDetection.KnownPlaces(new OpenCodeCli());
        places.ShouldContain("npm global");
        places.ShouldContain("~/.opencode/bin");

        var prefix = Path.Combine(_root, "npm-prefix");
        var bin = OperatingSystem.IsWindows() ? prefix : Path.Combine(prefix, "bin");
        Directory.CreateDirectory(bin);
        var name = OperatingSystem.IsWindows() ? "opencode.cmd" : "opencode";
        var path = Path.Combine(bin, name);
        File.WriteAllText(path, "#!/bin/sh\n");
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            p.Emit(spec.FileName.StartsWith("npm", StringComparison.OrdinalIgnoreCase) ? prefix : "x");
            p.ExitWith(0);
            return p;
        });

        var found = await CliDetection.FindAsync(new OpenCodeCli(), runner, CancellationToken.None);

        found.ShouldContain(i => i.Path == path && i.Source == "npm global");
    }

    [Fact]
    public async Task An_npm_that_does_not_answer_is_stopped_and_the_search_goes_on_without_it()
    {
        // CB-2610: setup ended with a stack trace when `npm prefix -g` took longer than its 8 seconds.
        FakeProcess? npm = null;
        var runner = new Runner(spec =>
        {
            var p = new FakeProcess(spec);
            if (spec.FileName.StartsWith("npm", StringComparison.OrdinalIgnoreCase)) npm = p;
            else p.ExitWith(0);
            return p;
        });

        var found = await CliDetection.FindAsync(new KiloCli(), runner, CancellationToken.None);

        found.ShouldNotContain(i => i.Source == "npm global");
        npm.ShouldNotBeNull().Killed.ShouldBeTrue();
        using var gaveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Should.ThrowAsync<OperationCanceledException>(() => CliDetection.FindAsync(new KiloCli(), runner, gaveUp.Token));
    }

    private sealed class Runner(Func<ProcessSpec, IAgentProcess> start) : IProcessRunner
    {
        public IAgentProcess Start(ProcessSpec spec) => start(spec);
    }
}