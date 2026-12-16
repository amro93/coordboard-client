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
        Directory.CreateDirectory(prefix);
        var command = OperatingSystem.IsWindows() ? "kilo.cmd" : "kilo";
        var path = Path.Combine(prefix, command);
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

    private sealed class Runner(Func<ProcessSpec, IAgentProcess> start) : IProcessRunner
    {
        public IAgentProcess Start(ProcessSpec spec) => start(spec);
    }
}