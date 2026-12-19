using Coordboard.Client.Doctor;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-1624: paths read from command lines and settings parse the same on Windows and Linux.</summary>
public sealed class PortablePathTests
{
    [Theory]
    [InlineData(@"D:\Repos\coordboard-agent-tools\coordboard-cb-client-f7b98e6\coordboard-client.exe", "coordboard-client.exe", "coordboard-client", @"D:\Repos\coordboard-agent-tools\coordboard-cb-client-f7b98e6")]
    [InlineData("/opt/coordboard/coordboard-cb-client-f7b98e6/coordboard-client", "coordboard-client", "coordboard-client", "/opt/coordboard/coordboard-cb-client-f7b98e6")]
    [InlineData(@"C:/Users/me/AppData/Local/Claude-Data/abc/claude-code/2.1.3/x64/claude.exe", "claude.exe", "claude", "C:/Users/me/AppData/Local/Claude-Data/abc/claude-code/2.1.3/x64")]
    [InlineData(@"<repo>\kilo.txt", "kilo.txt", "kilo", "<repo>")]
    [InlineData("claude.exe", "claude.exe", "claude", null)]
    [InlineData(@"C:\client", "client", "client", @"C:\")]
    [InlineData("/work", "work", "work", "/")]
    [InlineData(@"C:\", "", "", null)]
    [InlineData(".bashrc", ".bashrc", ".bashrc", null)]
    public void Names_and_folders_split_on_both_separators(string path, string name, string stem, string? folder)
    {
        PortablePath.FileName(path).ShouldBe(name);
        PortablePath.FileNameWithoutExtension(path).ShouldBe(stem);
        PortablePath.DirectoryName(path).ShouldBe(folder);
    }

    [Fact]
    public void A_native_path_parses_as_the_system_path_does()
    {
        var native = Path.Combine(Path.GetTempPath(), "coordboard", "client.json");
        PortablePath.FileName(native).ShouldBe(Path.GetFileName(native));
        PortablePath.FileNameWithoutExtension(native).ShouldBe(Path.GetFileNameWithoutExtension(native));
        PortablePath.DirectoryName(native).ShouldBe(Path.GetDirectoryName(native));
        PortablePath.FullPath(native).ShouldBe(Path.GetFullPath(native));
    }

    [Fact]
    public void A_windows_rooted_path_is_kept_whole_where_the_system_cannot_root_it()
    {
        const string config = @"C:\Users\x\AppData\Roaming\coordboard-cb\client.json";
        PortablePath.IsForeignRooted(config).ShouldBe(!OperatingSystem.IsWindows());
        PortablePath.IsForeignRooted(@"\\server\share\client.json").ShouldBe(!OperatingSystem.IsWindows());
        PortablePath.IsForeignRooted("relative/client.json").ShouldBeFalse();
        PortablePath.FullPath(config).ShouldBe(OperatingSystem.IsWindows() ? Path.GetFullPath(config) : config);
    }
}
