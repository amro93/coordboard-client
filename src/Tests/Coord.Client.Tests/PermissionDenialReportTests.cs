using Coordboard.Client.Agents;

namespace Coord.Client.Tests;

/// <summary>CB-2304: a refused command is reported with its tool and the first word of its command, never the whole command.</summary>
public sealed class PermissionDenialReportTests
{
    [Fact]
    public void A_result_line_names_each_denied_tool_and_only_the_first_word_of_its_command()
    {
        const string line = """{"type":"result","is_error":true,"result":"x","permission_denials":[{"tool_name":"Bash","tool_input":{"command":"git push origin agent/claude-ze-4-x --token=SECRET"}},{"tool_name":"Edit","tool_input":{"file_path":"C:/x/y.cs"}}]}""";

        var denials = PermissionDenialReport.FromResultLine(line);

        denials.Select(d => d.Tool + " " + (d.Word ?? "-")).ShouldBe(["Bash git", "Edit -"]);
    }

    [Fact]
    public void A_name_value_word_before_the_program_is_never_reported_as_the_first_word()
    {
        const string line = """{"type":"result","is_error":true,"result":"x","permission_denials":[{"tool_name":"Bash","tool_input":{"command":"API_TOKEN=s3cret curl https://x"}}]}""";

        PermissionDenialReport.FromResultLine(line).Select(d => d.Tool + " " + (d.Word ?? "-")).ShouldBe(["Bash curl"]);
    }

    [Fact]
    public void A_result_line_without_denials_reports_none()
    {
        PermissionDenialReport.FromResultLine("""{"type":"result","is_error":false}""").ShouldBeEmpty();
        PermissionDenialReport.FromResultLine("not json").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Claude requested permissions to write to C:/x/y.cs, but you haven't granted it yet.", "Write -")]
    [InlineData("Claude requested permissions to read from C:/x, but you haven't granted it yet.", "Read -")]
    [InlineData("This command requires approval", "Bash -")]
    public void An_older_refusal_text_gives_the_tool_only(string text, string expected) =>
        PermissionDenialReport.FromText(text).Select(d => d.Tool + " " + (d.Word ?? "-")).ShouldBe([expected]);

    [Fact]
    public void An_unrecognised_text_reports_nothing()
    {
        PermissionDenialReport.FromText("the build finished").ShouldBeEmpty();
    }

    [Fact]
    public void The_report_line_for_the_board_names_each_refusal_by_tool_and_first_word()
    {
        PermissionDenialReport.Describe([new PermissionDenial("Bash", "git"), new PermissionDenial("Edit", null)])
            .ShouldBe("refused: Bash git; Edit");
        PermissionDenialReport.Describe([]).ShouldBe(string.Empty);
    }

    [Fact]
    public void A_claude_run_keeps_the_refused_commands_from_its_result_line()
    {
        const string line = """{"type":"result","is_error":true,"result":"x","permission_denials":[{"tool_name":"Bash","tool_input":{"command":"git push origin main"}},{"tool_name":"Edit","tool_input":{"file_path":"C:/x/y.cs"}}]}""";
        var usage = new RunUsage();

        OutputParsers.ParseClaudeStreamJson(line, usage);

        usage.RefusedCommands.Select(d => d.Tool + " " + (d.Word ?? "-")).ShouldBe(["Bash git", "Edit -"]);
    }
}
