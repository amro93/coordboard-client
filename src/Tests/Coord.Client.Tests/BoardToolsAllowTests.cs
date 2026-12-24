using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// CB-588: headless Claude Code never auto-allows an MCP tool, and approval_request refuses board tools on purpose, so
/// the claude-code adapter allows the board MCP server itself (<c>--allowedTools mcp__coordboard</c>). The board's own
/// permissions (SOP 33) still decide every call server-side.
/// </summary>
public sealed class BoardToolsAllowTests
{
    private static RunContext Ctx(bool fresh = true, bool readOnly = false, bool supervised = false) =>
        new("claude-builder-1", "CB", null, Guid.NewGuid(), fresh, "PROMPT", @"D:\work", "tok",
            "http://127.0.0.1:7789/mcp?project=CB", supervised, readOnly);

    private static int AllowCount(IReadOnlyList<string> args) => args.Count(a => a == "--allowedTools");

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void The_claude_code_adapter_allows_the_board_tools_once_on_fresh_resumed_and_read_only_runs(bool fresh, bool readOnly)
    {
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);

        var spec = adapter.Build(Ctx(fresh, readOnly, supervised: true));

        TemplateAdapter.AllowsBoardTools(spec.Args).ShouldBeTrue();
        AllowCount(spec.Args).ShouldBe(1);
        spec.Args.ShouldContain("--permission-prompt-tool"); // other tools still go to the PO as approvals
    }

    [Fact]
    public void A_client_json_adapter_written_before_the_allow_still_gets_it()
    {
        // The claude-code adapter as client.json carried it before CB-588: no allow anywhere.
        var old = new AdapterConfig
        {
            Command = "claude",
            FreshArgs = ["-p", "--output-format", "stream-json", "--verbose", "--session-id", "{sessionId}",
                "--permission-prompt-tool", "mcp__coordboard__approval_request"],
            ResumeArgs = ["-p", "--output-format", "stream-json", "--verbose", "--resume", "{sessionId}",
                "--permission-prompt-tool", "mcp__coordboard__approval_request"],
            ReadOnlyArgs = ["--allowedTools", "mcp__coordboard", "--disallowedTools", "Edit Write MultiEdit NotebookEdit Bash"],
            PromptVia = "stdin",
            Parser = "claude-stream-json",
        };
        var config = new ClientConfig();
        config.Adapters["claude-code"] = old;
        var adapter = new TemplateAdapter("claude-code", DefaultAdapters.Resolve(config, "Claude Code"));

        var fresh = adapter.Build(Ctx());
        TemplateAdapter.AllowsBoardTools(fresh.Args).ShouldBeTrue();
        fresh.Args.TakeLast(4).ShouldBe(["--allowedTools", "mcp__coordboard", "--input-format", "stream-json"]);

        var resume = adapter.Build(Ctx(fresh: false));
        TemplateAdapter.AllowsBoardTools(resume.Args).ShouldBeTrue();

        // Its old read-only args already allow the board: no second allow is added.
        var readOnly = adapter.Build(Ctx(readOnly: true));
        AllowCount(readOnly.Args).ShouldBe(1);
    }

    [Theory]
    [InlineData("mcp__coordboard", true)]
    [InlineData("Read mcp__coordboard", true)]
    [InlineData("Read,mcp__coordboard", true)]
    [InlineData("mcp__coordboard__task_update", false)]
    [InlineData("Read", false)]
    public void An_allow_list_counts_only_when_it_names_the_whole_board_server(string list, bool allows)
    {
        TemplateAdapter.AllowsBoardTools(["-p", "--allowedTools", list]).ShouldBe(allows);
        TemplateAdapter.AllowsBoardTools(["-p", "--allowed-tools", list]).ShouldBe(allows);
    }

    [Fact]
    public void Other_apps_get_no_claude_allow()
    {
        var adapter = new TemplateAdapter("kilo-code", DefaultAdapters.All["kilo-code"]);

        adapter.Build(Ctx()).Args.ShouldNotContain("--allowedTools");
    }

    [Fact]
    public void The_claude_code_cli_allows_the_board_tools()
    {
        var spec = new ClaudeCodeCli().Build(@"D:\work", "PROMPT", Guid.NewGuid().ToString());

        TemplateAdapter.AllowsBoardTools(spec.ArgumentList).ShouldBeTrue();
    }

    /// <summary>
    /// Spike (costs tokens): <c>COORD_CLI_SPIKE=1 dotnet test --filter BoardToolsAllowTests</c>. The real Claude Code CLI
    /// runs in an empty folder (no .claude settings) with the adapter's args against a stand-in board MCP server and must
    /// call task_update and board_done. Note: an allow in the host user's own ~/.claude settings would also let it pass;
    /// the unit tests above pin the args.
    /// </summary>
    [Fact]
    public async Task A_headless_run_in_a_folder_without_settings_can_call_task_update_and_board_done()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("COORD_CLI_SPIKE") == "1",
            "spike: set COORD_CLI_SPIKE=1 to start the real CLI (it costs tokens)");
        var exe = CommandResolver.TryFind("claude");
        Assert.SkipWhen(exe is null, "claude is not installed on this host");

        var calls = new ConcurrentQueue<string>();
        await using var board = await StartFakeBoardAsync(calls);
        var url = board.Urls.First() + "/mcp";
        var work = Directory.CreateTempSubdirectory("cb588-");
        try
        {
            var adapter = new TemplateAdapter("claude-code", DefaultAdapters.All["claude-code"]);
            var prompt = "Call the coordboard tool task_update with key CB-1 and status code_review. "
                + "Then call the coordboard tool board_done with id 1 and note done. Then reply with exactly DONE.";
            var spec = adapter.Build(new RunContext("claude-builder-1", "CB",
                Environment.GetEnvironmentVariable("COORD_CLI_SPIKE_MODEL"), Guid.NewGuid(), true, prompt,
                work.FullName, "spike-token", url, IsSupervised: true));

            var psi = new ProcessStartInfo(exe!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = work.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in spec.Args) psi.ArgumentList.Add(arg);
            foreach (var (k, v) in spec.Env) psi.Environment[k] = v;

            using var proc = Process.Start(psi).ShouldNotBeNull();
            await proc.StandardInput.WriteAsync(spec.StdIn);
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                proc.Kill(entireProcessTree: true);
                throw new Xunit.Sdk.XunitException($"claude did not finish within 3 minutes (stderr: {await stderr})");
            }

            var output = await stdout;
            proc.ExitCode.ShouldBe(0, $"stderr: {await stderr}");
            output.ShouldNotContain("\"permission_denials\":[{", Case.Sensitive, "a board tool was refused");
            calls.ShouldContain("task_update");
            calls.ShouldContain("board_done");
            calls.ShouldNotContain("approval_request", "a board tool went to the approval prompt instead of being allowed");
        }
        finally
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (IOException)
            {
                // a CLI may still hold a file for a moment; the temp folder is cleaned by the OS
            }
        }
    }

    /// <summary>A minimal streamable-HTTP MCP server with two board tools that records each call's tool name.</summary>
    private static async Task<WebApplication> StartFakeBoardAsync(ConcurrentQueue<string> calls)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/mcp", () => Results.StatusCode(405));
        app.MapPost("/mcp", async (HttpContext http) =>
        {
            var req = (await JsonNode.ParseAsync(http.Request.Body).ConfigureAwait(false))!;
            var id = req["id"]?.DeepClone();
            var method = req["method"]!.GetValue<string>();
            if (id is null)
            {
                return Results.StatusCode(202); // a notification
            }

            JsonNode result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = req["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "coordboard", ["version"] = "spike" },
                },
                "tools/list" => new JsonObject
                {
                    ["tools"] = new JsonArray(Tool("task_update", "key", "status"), Tool("board_done", "id", "note"),
                        // the adapter's --permission-prompt-tool must exist; like the real board it refuses board tools
                        Tool("approval_request", "tool_name", "input")),
                },
                "tools/call" => Called(req["params"]!["name"]!.GetValue<string>()),
                _ => new JsonObject(),
            };
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            return Results.Text(response.ToJsonString(), "application/json");
        });
        await app.StartAsync().ConfigureAwait(false);
        return app;

        JsonNode Called(string name)
        {
            calls.Enqueue(name);
            if (name == "approval_request")
            {
                var deny = JsonSerializer.Serialize(new { behavior = "deny", message = "not approved in the spike" });
                return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = deny }) };
            }

            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"{name}: ok" }),
            };
        }

        static JsonObject Tool(string name, string a, string b) => new()
        {
            ["name"] = name,
            ["description"] = $"Board tool {name}.",
            ["inputSchema"] = JsonSerializer.SerializeToNode(new
            {
                type = "object",
                properties = new Dictionary<string, object> { [a] = new { type = "string" }, [b] = new { type = "string" } },
            }),
        };
    }
}
