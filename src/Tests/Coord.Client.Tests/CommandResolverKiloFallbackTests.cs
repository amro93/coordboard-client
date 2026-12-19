using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1588: a service started without the interactive shell finds kilo in the installer's home folder.</summary>
public sealed class CommandResolverKiloFallbackTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cb1588-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static void ShouldBePath(string? actual, string expected)
    {
        if (OperatingSystem.IsWindows())
        {
            actual.ShouldBe(expected, StringCompareShould.IgnoreCase);
        }
        else
        {
            actual.ShouldBe(expected);
        }
    }

    [Fact]
    public void Kilo_is_found_in_the_installer_folder_when_it_is_not_on_PATH()
    {
        using var scope = CommandResolver.Isolate();
        var exe = OperatingSystem.IsWindows() ? "kilo.exe" : "kilo";
        var bin = Path.Combine(_root, ".kilo", "bin");
        Directory.CreateDirectory(bin);
        var path = Path.Combine(bin, exe);
        File.WriteAllText(path, "");

        ShouldBePath(CommandResolver.TryFindIn("kilo", _root, ""), path);
    }

    [Fact]
    public void PATH_still_wins_over_the_kilo_installer_fallback()
    {
        using var scope = CommandResolver.Isolate();
        var exe = OperatingSystem.IsWindows() ? "kilo.exe" : "kilo";
        var bin = Path.Combine(_root, ".kilo", "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, exe), "");
        var pathDir = Path.Combine(_root, "path");
        Directory.CreateDirectory(pathDir);
        var onPath = Path.Combine(pathDir, exe);
        File.WriteAllText(onPath, "");

        ShouldBePath(CommandResolver.TryFindIn("kilo", _root, pathDir), onPath);
    }
}
