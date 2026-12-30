using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>CB-3029: the hand-over's line about tests a change removes, skips or moves, counted from git.</summary>
public sealed class TestChangesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cb3029-").FullName;

    private const string CSharp = """
        public class ATests
        {
            [Fact]
            public void One() { }

            [Theory]
            [InlineData(1)]
            public async Task Two(int n) { }
        }
        """;

    private const string Page = """
        test("opens the page", async ({ page }) => {});
        test('saves', async () => {});
        """;

    public TestChangesTests()
    {
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "t@example.test");
        Git("config", "user.name", "t");
        Write("src/Tests/ATests.cs", CSharp);
        Write("web/tests/page.spec.ts", Page);
        Write("py/test_x.py", "def test_a():\n    pass\n\nasync def test_b():\n    pass\n");
        Write("src/App.cs", "class App { }");
        Commit();
        Git("checkout", "-q", "-b", "agent/claude-bell-CB-1");
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Write(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
        return output.Trim();
    }

    private string Commit()
    {
        Git("add", "-A");
        Git("commit", "-q", "-m", "CB-1: x");
        return Git("rev-parse", "HEAD");
    }

    private async Task<TestChangeCount> CountAsync(string commit) =>
        (await TestChanges.CountAsync(_dir, commit, TestChanges.DefaultSkips, CancellationToken.None)).ShouldNotBeNull();

    [Fact]
    public async Task A_deleted_test_file_and_a_new_skip_are_both_in_the_line()
    {
        File.Delete(Path.Combine(_dir, "src/Tests/ATests.cs"));
        Write("web/tests/page.spec.ts", Page.Replace("test('saves'", "test.skip('saves'", StringComparison.Ordinal));

        // Word for word what the board reads (Coord.Tests, TestChangeLineTests).
        (await CountAsync(Commit())).Line().ShouldBe(
            "Test changes, counted by the client: this change removes 2 tests (1 test file deleted), skips 1 test and moves 0 test files. Gone or renamed: One, Two.");
    }

    [Fact]
    public async Task A_test_file_that_only_moves_is_moved_and_not_removed()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "src/Tests/Sub"));
        Git("mv", "src/Tests/ATests.cs", "src/Tests/Sub/ATests.cs");
        (await CountAsync(Commit())).Line().ShouldBe(
            "Test changes, counted by the client: this change removes 0 tests (0 test files deleted), skips 0 tests and moves 1 test file.");
    }

    [Fact]
    public async Task Tests_that_go_to_another_file_git_does_not_see_as_a_rename_count_as_moved()
    {
        File.Delete(Path.Combine(_dir, "py/test_x.py"));
        Write("py/test_y.py", string.Concat(Enumerable.Range(0, 60).Select(i => $"def test_new_{i}():\n    assert {i} + 1 == {i + 1}\n\n")) + "def test_b():\n    pass\n\ndef test_a():\n    pass\n");
        var count = await CountAsync(Commit());
        (count.RemovedFiles, count.RemovedTests.Count, count.MovedFiles).ShouldBe((0, 0, 1));
    }

    [Fact]
    public async Task One_test_case_taken_out_of_a_file_is_removed_and_named()
    {
        Write("py/test_x.py", "def test_a():\n    pass\n");
        var count = await CountAsync(Commit());
        (count.RemovedFiles, string.Join(",", count.RemovedTests), count.Skipped, count.MovedFiles).ShouldBe((0, "test_b", 0, 0));
    }

    [Fact]
    public void A_removed_tests_title_is_named_in_plain_words() =>
        new TestChangeCount(0, ["saves 3/3 for @amr, see CB-12 | #7 (5 passed)", new string('x', 80)], 0, 0).Line().ShouldNotBeNull()
            .ShouldEndWith($"Gone or renamed: saves for amr see CB passed, {new string('x', 60)}....");

    [Fact]
    public async Task A_change_without_a_test_change_and_one_that_adds_tests_have_no_line()
    {
        Write("src/App.cs", "class App { int Skip = 1; }");
        (await CountAsync(Commit())).Line().ShouldBeNull();
        Write("web/tests/new.spec.ts", "test(\"new\", async () => {});\n");
        (await CountAsync(Commit())).Line().ShouldBeNull();
    }

    [Theory]
    [InlineData("[Fact(Skip = \"later\")]", 1)]
    [InlineData("  test.describe.skip(\"x\", () => {", 1)]
    [InlineData("@pytest.mark.skipif(True, reason='x')", 1)]
    [InlineData("var rows = all.Skip(5);", 0)]
    public void The_usual_marks_find_a_skipped_test(string line, int expected) =>
        TestChanges.SkipsIn(line, TestChanges.DefaultSkips).ShouldBe(expected);

    private sealed class Tokens : IDeviceTokenSource
    {
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult("device");

        public void Invalidate() { }
    }

    private HandoverTestChanges Handover(FakeServerApi api) => new(api, new Tokens(), new ConfigStore(null, new ClientConfig
    {
        Server = "https://board.test",
        Project = "CB",
        Agents = { ["claude-bell"] = new AgentLocalConfig { WorkDir = _dir } },
    }), new GitWorkspaceProbe(), new ActivityLog(new FakeTimeProvider()));

    private static byte[] Call(string note) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        jsonrpc = "2.0",
        id = 7,
        method = "tools/call",
        @params = new { name = "task_update", arguments = new { key = "CB-1", status = "code_review", note, release_note = "x" } },
    });

    private static string NoteOf(byte[] body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("params").GetProperty("arguments").GetProperty("note").GetString()!;

    [Fact]
    public async Task The_hand_over_gets_the_line_for_its_own_commit_and_nothing_else_changes()
    {
        var trunk = Git("rev-parse", "main");
        File.Delete(Path.Combine(_dir, "py/test_x.py"));
        var note = $"Rebased onto {trunk}, commit {Commit()[..10]}.";
        var body = Call(note);

        var sent = await Handover(new FakeServerApi()).AddAsync("claude-bell", "CB-1", note, body, CancellationToken.None);

        NoteOf(sent).ShouldBe($"{note}\nTest changes, counted by the client: this change removes 2 tests (1 test file deleted), skips 0 tests and moves 0 test files. Gone or renamed: test_a, test_b.");
        Encoding.UTF8.GetString(sent).ShouldContain("\"release_note\":\"x\"");
    }

    [Fact]
    public async Task In_a_batch_the_line_goes_into_the_hand_over_at_its_place()
    {
        // CB-2933: a batch is an array of calls; the others keep their own notes.
        File.Delete(Path.Combine(_dir, "py/test_x.py"));
        var note = $"commit {Commit()}";
        var body = Encoding.UTF8.GetBytes($"[{Encoding.UTF8.GetString(Call("first"))},{Encoding.UTF8.GetString(Call(note))}]");

        var sent = await Handover(new FakeServerApi()).AddAsync("claude-bell", "CB-1", note, body, CancellationToken.None, at: 1);

        var notes = JsonDocument.Parse(sent).RootElement.EnumerateArray().Select(c => NoteOf(JsonSerializer.SerializeToUtf8Bytes(c))).ToList();
        notes.Count.ShouldBe(2);
        notes[0].ShouldBe("first");
        notes[1].ShouldStartWith(note + "\nTest changes, counted by the client:");
    }

    [Fact]
    public async Task What_can_not_be_counted_goes_through_unchanged()
    {
        File.Delete(Path.Combine(_dir, "py/test_x.py"));
        var commit = Commit();
        var off = new FakeServerApi { TestChangeSettingResult = new TestChangeSetting(false, null) };
        foreach (var (api, handle, note) in new[]
                 {
                     (off, "claude-bell", $"commit {commit}"),                                  // switched off in the project
                     (new FakeServerApi(), "claude-bell", "commit 0badc0de0badc0de"),           // a commit of another repository
                     (new FakeServerApi(), "claude-bell", "no code"),
                     (new FakeServerApi(), "someone-else", $"commit {commit}"),                 // no folder on this computer
                 })
        {
            var body = Call(note);
            (await Handover(api).AddAsync(handle, "CB-1", note, body, CancellationToken.None)).ShouldBeSameAs(body);
        }
    }

    [Fact]
    public async Task The_projects_own_marks_are_used()
    {
        Write("web/tests/page.spec.ts", Page + "\n// @Ignore\n");
        var note = $"commit {Commit()}";
        var api = new FakeServerApi { TestChangeSettingResult = new TestChangeSetting(true, ["@Ignore"]) };
        NoteOf(await Handover(api).AddAsync("claude-bell", "CB-1", note, Call(note), CancellationToken.None)).ShouldContain("skips 1 test and");
    }
}
