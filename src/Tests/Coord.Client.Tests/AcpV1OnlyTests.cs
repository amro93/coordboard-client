using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1207: coordboard speaks ACP v1 only (SalmonEgg.Acp 1.2.0). The library marks its v2 APIs [Experimental("SEACP002")], so
/// using one is a compile error unless that diagnostic is suppressed; and it leaves 26 draft JsonTypeInfo entries on
/// <c>AcpJsonContext.Default</c> without the attribute. The client's production code needs neither: this guard fails on any
/// <c>AcpJsonContext</c> reference under src/Client and on any suppression of SEACP002 under src. The coordboard repository
/// keeps the same guard over its own code.
/// </summary>
public sealed partial class AcpV1OnlyTests
{
    [Fact]
    public void Production_code_never_references_AcpJsonContext()
    {
        var root = RepositoryRoot();

        var hits = new[] { Path.Combine("src", "Client") }
            .Select(r => Path.Combine(root, r))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories))
            .Where(f => !IsBuildOutput(f))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => l.Text.Contains("AcpJsonContext", StringComparison.Ordinal))
            .Select(l => $"{Path.GetRelativePath(root, l.File)}:{l.Line}")
            .ToList();

        hits.ShouldBeEmpty("ACP v1 only (CB-1207): AcpJsonContext carries un-annotated ACP v2 draft types; go through AcpClient");
    }

    [Fact]
    public void Nothing_under_src_suppresses_the_ACP_v2_experimental_diagnostic()
    {
        var root = RepositoryRoot();
        string[] patterns = ["*.csproj", "*.props", "*.targets", ".editorconfig", ".globalconfig", "*.cs"];

        var hits = patterns
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, "src"), p, SearchOption.AllDirectories))
            .Where(f => !IsBuildOutput(f) && !f.EndsWith(nameof(AcpV1OnlyTests) + ".cs", StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => l.Text.Contains("SEACP002", StringComparison.OrdinalIgnoreCase) && Suppression().IsMatch(l.Text))
            .Select(l => $"{Path.GetRelativePath(root, l.File)}:{l.Line}: {l.Text.Trim()}")
            .ToList();

        hits.ShouldBeEmpty("ACP v1 only (CB-1207): SEACP002 keeps the SalmonEgg.Acp v2 APIs a compile error; never suppress it");
    }

    [GeneratedRegex(@"NoWarn|WarningsNotAsErrors|#pragma\s+warning\s+disable|SuppressMessage|dotnet_diagnostic\.SEACP002\.severity\s*=\s*(none|silent|suggestion)", RegexOptions.IgnoreCase)]
    private static partial Regex Suppression();

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Client", "Coordboard.Client", "Coordboard.Client.csproj")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("the client's repository root is not above the test folder");
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        || path.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
}
