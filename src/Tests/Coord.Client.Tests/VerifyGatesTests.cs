using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client.Agents;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-510 (sop-v2/08 §1): the verification gates run in the worktree, fail fast, and a secret blocks the card.
/// </summary>
public sealed class VerifyGatesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("verify-gates-").FullName;

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.ShouldBe(0, p.StandardError.ReadToEnd());
    }

    private string Spec(object spec) => JsonSerializer.Serialize(spec);

    private void Base(string allowed = "src/")
    {
        Git("init", "-q");
        Git("branch", "-M", "main");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test");
        Directory.CreateDirectory(Path.Combine(_dir, "src"));
        File.WriteAllText(Path.Combine(_dir, "src", "a.txt"), "base\n");
        Git("add", ".");
        Git("commit", "-qm", "base");
        Git("checkout", "-q", "-b", "agent/card");
    }

    private void Commit(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.AppendAllText(full, text);
        Git("add", ".");
        Git("commit", "-qm", "change");
    }

    [Fact]
    public async Task C12_an_out_of_scope_file_is_reported()
    {
        Base();
        Commit("src/a.txt", "in scope\n");
        Commit("docs/leak.md", "out\n");

        var failure = await VerifyGates.RunAsync(Spec(new { allowedPaths = new[] { "src/" }, forbiddenPaths = Array.Empty<string>(), verify = new { build = (string?)null, test = (string?)null }, acceptance = Array.Empty<object>(), maxDiffLines = 1500 }), _dir, CancellationToken.None);

        failure.ShouldNotBeNull();
        failure.Gate.ShouldBe("scope");
        failure.Output.ShouldContain("docs/leak.md");
        failure.Fatal.ShouldBeFalse();
    }

    [Fact]
    public async Task C13_a_failing_test_is_a_nudge_with_its_output()
    {
        Base();
        Commit("src/a.txt", "change\n");

        var failure = await VerifyGates.RunAsync(Spec(new { allowedPaths = new[] { "src/" }, forbiddenPaths = Array.Empty<string>(), verify = new { build = (string?)null, test = "dotnet --definitely-not-a-flag" }, acceptance = Array.Empty<object>(), maxDiffLines = 1500 }), _dir, CancellationToken.None);

        failure.ShouldNotBeNull();
        failure.Gate.ShouldBe("test");
        failure.Fatal.ShouldBeFalse();
        failure.Output.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_planted_secret_is_fatal()
    {
        Base();
        Commit("src/secret.txt", "api_key=super-secret-123456\n");

        var failure = await VerifyGates.RunAsync(Spec(new { allowedPaths = new[] { "src/" }, forbiddenPaths = Array.Empty<string>(), verify = new { build = (string?)null, test = (string?)null }, acceptance = Array.Empty<object>(), maxDiffLines = 1500 }), _dir, CancellationToken.None);

        failure.ShouldNotBeNull();
        failure.Gate.ShouldBe("secrets");
        failure.Fatal.ShouldBeTrue();
    }
}