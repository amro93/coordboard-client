using System.Diagnostics;
using Coordboard.Client.Config;
using Coordboard.Client.Doctor;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2972: Linux cuts a process name to 15 characters ("coordboard-clie"), so the client did not recognise its own processes there:
/// a restart found no running app and opened a second Claude Code on the same conversation.
/// </summary>
public sealed class LinuxProcessTests
{
    private const string Client = "/home/pat/.local/share/coordboard-client/1.5.0/coordboard-client";
    private const string Claude = "/home/pat/.local/bin/claude";

    /// <summary>A process as <c>/proc</c> gives it: the name in <c>stat</c> cut to 15 characters, the arguments with a NUL after each.</summary>
    private static ProcessInfo P(int pid, int parent, string name, string? program, params string[] args) =>
        SystemProbe.FromProc(pid, $"{pid} ({(name.Length > 15 ? name[..15] : name)}) S {parent} {pid} {pid} 0 -1 4194304",
            string.Concat(args.Select(a => a + "\0")), () => program);

    private static SystemSnapshot List(params ProcessInfo[] processes) => new(processes, new Dictionary<int, IReadOnlyList<int>>());

    [Fact]
    public void The_app_of_a_hand_attached_agent_is_found_so_a_restart_stops_it_first()
    {
        var list = List(
            P(10, 1, "gnome-terminal-server", "/usr/libexec/gnome-terminal-server", "/usr/libexec/gnome-terminal-server"),
            P(11, 10, "bash", "/usr/bin/bash", "bash"),
            P(12, 11, "claude", Claude, Claude, "--resume", "0197"),
            P(13, 12, "coordboard-client", Client, Client, "mcp", "win-claude"),
            P(14, 1, "coordboard-client", Client, Client));

        AppRestarter.AppProcessesOf(list, "win-claude", Claude, new ClientConfig(), out var unidentified).Select(p => p.Pid).ShouldBe([12]);

        unidentified.ShouldBeEmpty();
        list.Processes.Select(p => ClientProcess.From(p)?.Mode).ShouldBe([null, null, null, "mcp", "serve"]);
        ProcessTree.IsBoardHelper(list.Processes[3]).ShouldBeTrue();
        list.Processes[0].Name.ShouldBe("gnome-terminal-server");
    }

    [Theory]
    [InlineData(Client, Client, "coordboard-client")]
    [InlineData("coordboard-client", Client, "coordboard-client")]
    [InlineData("coordboard-client", null, "coordboard-client")]
    [InlineData("something else", Client, "coordboard-client")]
    [InlineData("something else", null, "coordboard-clie")]
    [InlineData("", null, "coordboard-clie")]
    public void A_cut_name_is_completed_from_the_program_only(string first, string? program, string name) =>
        P(20, 1, "coordboard-client", program, first).Name.ShouldBe(name);

    [Fact]
    public void A_name_that_is_not_cut_stays_and_its_program_is_not_asked()
    {
        var p = SystemProbe.FromProc(21, "21 (my (odd) app) S 7 21", "/usr/bin/python3\0x.py\0", () => throw new InvalidOperationException("asked"));

        (p.Name, p.ParentPid, p.CommandLine).ShouldBe(("my (odd) app", 7, "/usr/bin/python3 x.py"));
    }

    [Fact]
    public void A_settings_file_in_a_folder_with_a_space_stays_one_argument()
    {
        var client = ClientProcess.From(P(22, 1, "coordboard-client", Client, Client, "mcp", "kilo-dev", "--config", "/home/pat/My board/client.json"));

        client.ShouldNotBeNull();
        (client.Handle, client.ConfigPath).ShouldBe(("kilo-dev", "/home/pat/My board/client.json"));
    }

    [Fact]
    public void One_build_started_by_its_path_and_by_its_bare_name_is_one_build()
    {
        ClientProcess.From(P(23, 1, "coordboard-client", Client, "coordboard-client", "mcp", "kilo-dev"))!.Install
            .ShouldBe(ClientProcess.From(P(24, 1, "coordboard-client", Client, Client))!.Install);
    }

    [Fact]
    public async Task The_real_list_has_the_whole_name_of_a_client_that_runs()
    {
        Assert.SkipUnless(Directory.Exists("/proc") && File.Exists("/bin/sleep"), "only Linux cuts the names");
        var folder = Directory.CreateTempSubdirectory("cb2972 ").FullName;
        var program = Path.Combine(folder, "coordboard-client");
        // A real program under the client's name: coreutils that are one file go by their name, so a shell runs the wait.
        File.Copy("/bin/sh", program);
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardInput = true };
        foreach (var a in new[] { "-c", "read line", "mcp", "win claude" }) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        try
        {
            var seen = (await new SystemProbe().SnapshotAsync(TestContext.Current.CancellationToken)).Find(p.Id);

            seen.ShouldNotBeNull();
            seen.Name.ShouldBe("coordboard-client");
            seen.ParentPid.ShouldBe(Environment.ProcessId);
            CommandLine.Split(seen.CommandLine!).ShouldBe([program, "-c", "read line", "mcp", "win claude"]);
        }
        finally
        {
            p.StandardInput.Close(); // its read ends, so it ends
            await p.WaitForExitAsync(CancellationToken.None);
            Directory.Delete(folder, recursive: true);
        }
    }
}
