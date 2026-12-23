using Coordboard.Client.Doctor;

namespace Coord.Client.Tests;

/// <summary>
/// CB-1256: Open window and Restart start the agent's app in a window of its own. Off Windows that means a terminal
/// emulator (Linux) or Terminal.app (macOS); a plain child process has no terminal, and Claude Code then falls back to
/// print mode and exits at once.
/// </summary>
public sealed class VisibleConsoleTests
{
    private const string Dir = "/home/me/repo";
    private static readonly string[] Claude = ["--resume", "abc", "--allowedTools", "mcp__coordboard"];

    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    private static readonly Func<string, string?> X11 = Env(("DISPLAY", ":0"));

    private static Func<string, string?> Installed(params string[] names) =>
        name => names.Contains(name) ? $"/usr/bin/{name}" : null;

    private static ConsoleLaunch Linux(Func<string, string?> env, Func<string, string?> find) =>
        VisibleConsole.For(ConsoleHost.Linux, "/usr/local/bin/claude", Claude, Dir, env, find);

    [Fact]
    public void Linux_prefers_the_systems_x_terminal_emulator_with_dash_e()
    {
        var launch = Linux(X11, Installed("x-terminal-emulator", "xterm"));

        launch.FileName.ShouldBe("/usr/bin/x-terminal-emulator");
        launch.Args.ShouldBe(["-e", "/usr/local/bin/claude", .. Claude]);
        launch.WorkDir.ShouldBe(Dir);
    }

    [Theory]
    [InlineData("gnome-terminal", new[] { "--working-directory=/home/me/repo", "--" })]
    [InlineData("konsole", new[] { "--workdir", "/home/me/repo", "-e" })]
    [InlineData("xfce4-terminal", new[] { "--working-directory", "/home/me/repo", "-x" })]
    [InlineData("kitty", new[] { "--directory", "/home/me/repo" })]
    [InlineData("alacritty", new[] { "--working-directory", "/home/me/repo", "-e" })]
    [InlineData("wezterm", new[] { "start", "--cwd", "/home/me/repo", "--" })]
    [InlineData("foot", new[] { "--working-directory=/home/me/repo" })]
    [InlineData("xterm", new[] { "-e" })]
    public void Linux_passes_the_command_and_folder_the_way_each_terminal_takes_them(string terminal, string[] prefix)
    {
        var launch = Linux(X11, Installed(terminal));

        launch.FileName.ShouldBe($"/usr/bin/{terminal}");
        launch.Args.ShouldBe([.. prefix, "/usr/local/bin/claude", .. Claude]);
    }

    [Fact]
    public void Linux_uses_TERMINAL_first_when_it_names_a_known_terminal()
    {
        var launch = Linux(Env(("DISPLAY", ":0"), ("TERMINAL", "kitty")), Installed("x-terminal-emulator", "kitty"));

        launch.FileName.ShouldBe("/usr/bin/kitty");
        launch.Args.ShouldBe(["--directory", Dir, "/usr/local/bin/claude", .. Claude]);
    }

    [Fact]
    public void Linux_ignores_a_TERMINAL_it_does_not_know_how_to_drive()
    {
        var launch = Linux(Env(("DISPLAY", ":0"), ("TERMINAL", "my-term")), Installed("my-term", "xterm"));

        launch.FileName.ShouldBe("/usr/bin/xterm");
    }

    [Fact]
    public void Linux_on_wayland_counts_as_a_desktop_session()
    {
        Linux(Env(("WAYLAND_DISPLAY", "wayland-0")), Installed("foot")).FileName.ShouldBe("/usr/bin/foot");
    }

    [Fact]
    public void Linux_without_a_desktop_session_refuses_instead_of_a_hidden_start()
    {
        var ex = Should.Throw<VisibleConsoleUnavailableException>(() => Linux(Env(), Installed("xterm")));

        ex.Message.ShouldContain("no desktop session");
    }

    [Fact]
    public void Linux_without_a_terminal_says_what_to_install()
    {
        var ex = Should.Throw<VisibleConsoleUnavailableException>(() => Linux(X11, Installed()));

        ex.Message.ShouldContain("no terminal emulator");
        ex.Message.ShouldContain("TERMINAL");
    }

    [Fact]
    public void MacOS_opens_Terminal_with_the_folder_and_command_quoted_for_the_shell_and_applescript()
    {
        var launch = VisibleConsole.For(ConsoleHost.MacOS, "/opt/homebrew/bin/claude", ["--resume", "it's \"x\""], "/Users/me/my repo",
            Env(), Installed());

        launch.FileName.ShouldBe("osascript");
        launch.Args.ShouldBe([
            "-e", "tell application \"Terminal\"",
            "-e", "activate",
            "-e", "do script \"cd '/Users/me/my repo' && '/opt/homebrew/bin/claude' '--resume' 'it'\\\\''s \\\"x\\\"'\"",
            "-e", "end tell",
        ]);
    }

    private sealed class NoProbe : ISystemProbe
    {
        public Task<SystemSnapshot> SnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public void StartVisible_on_linux_starts_the_app_inside_the_terminal_never_hidden()
    {
        var started = new List<System.Diagnostics.ProcessStartInfo>();
        var apps = new AppProcesses(new NoProbe(), ConsoleHost.Linux, X11, Installed("xfce4-terminal"), psi =>
        {
            started.Add(psi);
            return 4242;
        });

        apps.StartVisible("/usr/local/bin/claude", Claude, Dir).ShouldBe(4242);

        var psi = started.ShouldHaveSingleItem();
        psi.FileName.ShouldBe("/usr/bin/xfce4-terminal");
        psi.ArgumentList.ShouldBe(["--working-directory", Dir, "-x", "/usr/local/bin/claude", .. Claude]);
        psi.WorkingDirectory.ShouldBe(Dir);
        psi.UseShellExecute.ShouldBeFalse();
    }

    [Fact]
    public void StartVisible_without_a_desktop_session_starts_nothing()
    {
        var started = 0;
        var apps = new AppProcesses(new NoProbe(), ConsoleHost.Linux, Env(), Installed("xterm"), _ => ++started);

        Should.Throw<VisibleConsoleUnavailableException>(() => apps.StartVisible("claude", Claude, Dir));
        started.ShouldBe(0);
    }

    [Fact]
    public void A_plain_start_for_the_client_update_still_starts_the_exe_itself_off_windows()
    {
        var started = new List<System.Diagnostics.ProcessStartInfo>();
        var apps = new AppProcesses(new NoProbe(), ConsoleHost.Linux, Env(), Installed(), psi =>
        {
            started.Add(psi);
            return 7;
        });

        apps.StartDetached("/opt/coordboard-client/coordboard-client", ["serve"], Dir).ShouldBe(7);

        var psi = started.ShouldHaveSingleItem();
        psi.FileName.ShouldBe("/opt/coordboard-client/coordboard-client");
        psi.ArgumentList.ShouldBe(["serve"]);
    }

    [Theory]
    [InlineData("gnome-terminal", new[] { "--title=kilo-1", "--working-directory=/home/me/repo", "--" })]
    [InlineData("konsole", new[] { "--title", "kilo-1", "--workdir", "/home/me/repo", "-e" })]
    [InlineData("xfce4-terminal", new[] { "--title=kilo-1", "--working-directory", "/home/me/repo", "-x" })]
    [InlineData("kitty", new[] { "--title", "kilo-1", "--directory", "/home/me/repo" })]
    [InlineData("alacritty", new[] { "--title", "kilo-1", "--working-directory", "/home/me/repo", "-e" })]
    [InlineData("foot", new[] { "--title=kilo-1", "--working-directory=/home/me/repo" })]
    [InlineData("xterm", new[] { "-T", "kilo-1", "-e" })]
    public void Linux_names_the_window_after_the_handle_where_the_terminal_has_a_title_option(string terminal, string[] prefix)
    {
        var launch = VisibleConsole.For(ConsoleHost.Linux, "/usr/local/bin/claude", Claude, Dir, X11, Installed(terminal), "kilo-1");

        launch.Args.ShouldBe([.. prefix, "/usr/local/bin/claude", .. Claude]);
    }

    [Fact]
    public void Linux_terminals_without_a_title_option_keep_the_app_title()
    {
        // CB-2008: x-terminal-emulator and wezterm have no title flag here; the window keeps the title the app sets.
        VisibleConsole.For(ConsoleHost.Linux, "/usr/local/bin/claude", Claude, Dir, X11, Installed("x-terminal-emulator"), "kilo-1")
            .Args.ShouldBe(["-e", "/usr/local/bin/claude", .. Claude]);
        VisibleConsole.For(ConsoleHost.Linux, "/usr/local/bin/claude", Claude, Dir, Env(("DISPLAY", ":0"), ("TERMINAL", "wezterm")),
            Installed("wezterm"), "kilo-1")
            .Args.ShouldBe(["start", "--cwd", Dir, "--", "/usr/local/bin/claude", .. Claude]);
    }

    [Fact]
    public void MacOS_sets_the_custom_title_of_the_new_terminal_window()
    {
        var launch = VisibleConsole.For(ConsoleHost.MacOS, "/opt/homebrew/bin/claude", [], "/Users/me/repo", Env(), Installed(), "kilo-1");

        launch.Args.ShouldContain("set custom title of front window to \"kilo-1\"");
        launch.Args[^1].ShouldBe("end tell");
    }

    [Fact]
    public void Windows_titled_start_runs_the_app_through_cmd_start_so_the_console_takes_the_title()
    {
        var psi = VisibleConsole.WindowsTitledStart("kilo-1", @"C:\bin\claude.cmd", ["--resume", "abc"], @"C:\repo",
            @"C:\Windows\System32\cmd.exe");

        psi.FileName.ShouldBe(@"C:\Windows\System32\cmd.exe");
        psi.Arguments.ShouldBe("/d /c start \"kilo-1\" /D \"C:\\repo\" \"C:\\bin\\claude.cmd\" --resume abc");
        psi.UseShellExecute.ShouldBeFalse();
    }

    [Fact]
    public void Windows_keeps_its_own_console_start()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => VisibleConsole.For(ConsoleHost.Windows, "claude", [], Dir, Env(), Installed()));
    }
}
