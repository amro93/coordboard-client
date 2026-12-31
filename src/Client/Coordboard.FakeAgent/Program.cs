using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Coordboard.FakeAgent;

/// <summary>
/// CB-500 (sop-v2/13 §3): <c>fake-agent</c>, a deterministic stand-in for an agent CLI. It behaves per <c>FAKE_MODE</c> and
/// prints a stream like Claude Code's <c>--output-format stream-json</c> (one JSON object per line), so the supervisor's
/// chaos tests drive every failure the real CLIs show without a model:
/// <list type="bullet">
/// <item><c>happy</c>: 3 tool events, commits src/ok.txt, acks done, exit 0.</item>
/// <item><c>no_ack</c>: commits src/x.txt, exit 0 without an ack.</item>
/// <item><c>hang</c>: 1 tool event, then never ends.</item>
/// <item><c>crash</c>: 1 tool event, a stderr line, exit 1.</item>
/// <item><c>loop</c>: exit 0 with no events, no commit, no ack (no progress).</item>
/// <item><c>ack_blocked</c>: acks blocked "need approval", exit 0.</item>
/// <item><c>rate_limit</c>: "429 rate limit" on stderr, exit 1.</item>
/// <item><c>usage_limit</c>: "usage limit reached, resets at 9am" on stderr, exit 1.</item>
/// <item><c>bad_scope</c>: commits outside the allowed paths (<c>FAKE_BAD_PATH</c>, default outside/forbidden.txt), acks done.</item>
/// <item><c>failing_tests</c>: commits the FAKE_TESTS_FAIL marker (so <c>fake-agent verify</c> fails), acks done.</item>
/// <item><c>slow_ack</c>: sleeps <c>FAKE_SLEEP</c> seconds (default 30), then acks done (zombie tests).</item>
/// <item><c>disk_full</c>: 1 tool event, a git "No space left on device" error on stderr, exit 1 (chaos C18, CB-513).</item>
/// <item><c>stderr_flood</c>: ~400 KB on stderr (more than a pipe buffer) before a normal ack and exit 0 (pipe drain test).</item>
/// </list>
/// The ack is a stream line <c>{"type":"board_ack","status":...,"note":...}</c>; with <c>FAKE_ACK_COMMAND</c> set it also runs
/// that command with the status and note as arguments. With <c>FAKE_ACK_BOARD=1</c> it acks on the board itself: one MCP
/// <c>tools/call board_ack</c> to <c>COORDBOARD_MCP_URL</c> with the run's task token (<c>COORDBOARD_AGENT_TOKEN</c>), as a
/// supervised agent does (CB-513: the chaos suite against a real board).
/// The mode is <c>FAKE_MODE</c>, or the first line of the file <c>FAKE_MODE_FILE</c> names when that file exists (CB-513).
/// <c>fake-agent verify</c> is a test command for the verify gate: exit 1 when the folder holds the FAKE_TESTS_FAIL marker.
/// <c>fake-agent echo-args ...</c> prints its arguments as a JSON array and exits 7 (CB-2635).
/// With <c>FAKE_ECHO_ARGS=1</c> it does the same for any arguments, so a start can be compared with what the page showed (CB-3619).
/// With <c>FAKE_ECHO_INPUT=1</c> it prints its arguments and all of its standard input as one JSON object and exits 0 (CB-3066).
/// <c>fake-agent acp</c> speaks ACP over stdin and stdout until its input ends (CB-1970). <c>FAKE_ACP</c> adds: <c>child</c>, a
/// process of its own that never ends; <c>deaf</c>, it answers no prompt and no cancel and stays when its input ends. Each process
/// adds a line with its id to the file <c>FAKE_PIDS</c> names.
/// Arguments like a real CLI are accepted and ignored except <c>--resume &lt;id&gt;</c>, which keeps the session id.
/// </summary>
public static class Program
{
    public const string FailMarker = "FAKE_TESTS_FAIL";

    public static readonly string[] Modes =
        ["happy", "no_ack", "hang", "crash", "loop", "ack_blocked", "rate_limit", "usage_limit", "bad_scope", "failing_tests", "slow_ack", "disk_full", "stderr_flood"];

    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "verify")
        {
            var failing = File.Exists(Path.Combine(Environment.CurrentDirectory, FailMarker));
            Console.WriteLine(failing ? "fake tests: 1 failed (FAKE_TESTS_FAIL is present)" : "fake tests: all passed");
            return failing ? 1 : 0;
        }

        if ((args.Length > 0 && args[0] == "echo-args") || Environment.GetEnvironmentVariable("FAKE_ECHO_ARGS") == "1")
        {
            Console.WriteLine(JsonSerializer.Serialize(args));
            return 7;
        }

        if (Environment.GetEnvironmentVariable("FAKE_ECHO_INPUT") == "1")
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
            Console.WriteLine(JsonSerializer.Serialize(new { args, input = input.ReadToEnd() }));
            return 0;
        }

        if (args.Length > 0 && args[0] == "acp") return Acp();
        if (args.Length > 0 && args[0] == "acp-child")
        {
            WritePid();
            Thread.Sleep(Timeout.Infinite);
        }

        if (args.Length > 0 && args[0] == "--version")
        {
            Console.WriteLine("fake-agent 1.0.0");
            return 0;
        }

        var mode = ModeFile() ?? Environment.GetEnvironmentVariable("FAKE_MODE") ?? "happy";
        var resume = Array.IndexOf(args, "--resume") is >= 0 and var r && r + 1 < args.Length ? args[r + 1] : null;
        var session = resume ?? "fake-" + (Environment.GetEnvironmentVariable("BOARD_TASK_ID") ?? "local");
        var run = new Run(session);
        // CB-513: with FAKE_LOG set, the prompt the client sent (stdin) goes to the log, so a chaos failure shows the nudge.
        if (Environment.GetEnvironmentVariable("FAKE_LOG") is { Length: > 0 } && Console.IsInputRedirected)
        {
            var prompt = Console.In.ReadToEnd();
            Run.Log($"{mode} prompt: {(prompt.Length > 600 ? prompt[..600] : prompt).ReplaceLineEndings(" | ")}");
        }

        switch (mode)
        {
            case "happy":
                run.Tool("Read", "README.md");
                run.Tool("Edit", "src/ok.txt");
                run.Tool("Bash", "git commit");
                run.Commit("src/ok.txt", "ok", "fake work");
                run.Ack("done", "fake done");
                return run.Result(ok: true, "fake done");
            case "no_ack":
                run.Tool("Edit", "src/x.txt");
                run.Commit("src/x.txt", "x", "fake work without ack");
                return run.Result(ok: true, "stopped without an ack");
            case "stderr_flood":
                run.Tool("Read", "README.md");
                // Far more than a 64 KB pipe buffer: the parent must drain stderr while the child writes it.
                for (var i = 0; i < 3000; i++)
                {
                    Console.Error.WriteLine($"fake-agent: flood {i:D4} " + new string('x', 120));
                }

                run.Ack("done", "stderr flood ok");
                return run.Result(ok: true, "stderr flood ok");
            case "hang":
                run.Tool("Bash", "sleep");
                Thread.Sleep(Timeout.Infinite);
                return 0;
            case "crash":
                run.Tool("Bash", "build");
                Console.Error.WriteLine("fake-agent: crashed (simulated segfault)");
                return 1;
            case "loop":
                return 0;
            case "ack_blocked":
                run.Tool("Read", "README.md");
                run.Ack("blocked", "need approval");
                return run.Result(ok: true, "blocked: need approval");
            case "rate_limit":
                Console.Error.WriteLine("429 rate limit");
                return 1;
            case "usage_limit":
                Console.Error.WriteLine("usage limit reached, resets at 9am");
                return 1;
            case "bad_scope":
                var bad = Environment.GetEnvironmentVariable("FAKE_BAD_PATH") ?? "outside/forbidden.txt";
                run.Tool("Edit", bad);
                run.Commit(bad, "out of scope", "fake work outside the allowed paths");
                run.Ack("done", "fake done (out of scope)");
                return run.Result(ok: true, "fake done");
            case "failing_tests":
                run.Tool("Edit", FailMarker);
                run.Commit(FailMarker, "the fake tests fail while this file exists", "fake work with failing tests");
                run.Ack("done", "fake done (tests fail)");
                return run.Result(ok: true, "fake done");
            case "slow_ack":
                var seconds = int.TryParse(Environment.GetEnvironmentVariable("FAKE_SLEEP"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 30;
                run.Tool("Bash", "sleep");
                Thread.Sleep(TimeSpan.FromSeconds(seconds));
                run.Ack("done", "fake done (late)");
                return run.Result(ok: true, "fake done");
            case "disk_full":
                run.Tool("Edit", "src/big.bin");
                Console.Error.WriteLine("fatal: unable to write new index file: No space left on device");
                return 1;
            default:
                Console.Error.WriteLine($"fake-agent: unknown mode '{mode}' (modes: {string.Join(", ", Modes)})");
                return 2;
        }
    }

    private static int Acp()
    {
        var what = (Environment.GetEnvironmentVariable("FAKE_ACP") ?? "").Split(',');
        var deaf = what.Contains("deaf");
        WritePid();
        if (what.Contains("child"))
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(start.FileName) == "dotnet") start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "fake-agent.dll"));
            start.ArgumentList.Add("acp-child");
            using var child = Process.Start(start);
        }

        while (Console.In.ReadLine() is { } line)
        {
            using var message = JsonDocument.Parse(line);
            if (!message.RootElement.TryGetProperty("id", out var id) || !message.RootElement.TryGetProperty("method", out var method)) continue;
            var result = method.GetString() switch
            {
                "initialize" => """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[],"agentInfo":{"name":"fake","version":"1.0"}}""",
                "session/new" => """{"sessionId":"s1"}""",
                "session/prompt" => deaf ? null : """{"stopReason":"end_turn"}""",
                _ => "{}",
            };
            if (result is not null) Console.WriteLine($"{{\"jsonrpc\":\"2.0\",\"id\":{id.GetRawText()},\"result\":{result}}}");
        }

        if (deaf) Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    private static void WritePid()
    {
        if (Environment.GetEnvironmentVariable("FAKE_PIDS") is not { Length: > 0 } file) return;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // CB-4246: one at a time. On Linux .NET keeps two that append apart neither by a lock nor by the system's own
                // append: both write where the file ended when they opened it, and one line is lost.
                using var turn = new FileStream(file + ".turn", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                File.AppendAllText(file, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "\n");
                return;
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(10); // another of them is writing
            }
        }
    }

    /// <summary>
    /// CB-513: with <c>FAKE_MODE_FILE</c> set, the mode is read from that file at each start (first line), so the chaos
    /// suite can change an agent's mode between turns (C13: failing tests, then happy). A missing or empty file: no mode.
    /// </summary>
    private static string? ModeFile()
    {
        var path = Environment.GetEnvironmentVariable("FAKE_MODE_FILE");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var line = File.ReadLines(path).FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(line) ? null : line;
    }

    private sealed class Run(string session)
    {
        private int _tool;

        private static void Emit(object line) => Console.Out.WriteLine(JsonSerializer.Serialize(line));

        public void Tool(string name, string target)
        {
            if (_tool++ == 0)
            {
                Emit(new { type = "system", subtype = "init", session_id = session });
            }

            Emit(new
            {
                type = "assistant",
                session_id = session,
                message = new { content = new object[] { new { type = "tool_use", name, input = new { file_path = target } } } },
            });
            Console.Out.Flush();
        }

        public void Commit(string path, string content, string message)
        {
            var full = Path.Combine(Environment.CurrentDirectory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // CB-513: appended, so a resumed turn (a nudge, a run after a crash) has something new to commit, as a real
            // agent's next turn does; a first run still writes exactly the content.
            File.AppendAllText(full, content + Environment.NewLine);
            Git("add", "-A");
            Git("-c", "user.name=fake-agent", "-c", "user.email=fake-agent@localhost", "commit", "-q", "-m", message);
        }

        public void Ack(string status, string note)
        {
            Emit(new { type = "board_ack", session_id = session, status, note });
            if (Environment.GetEnvironmentVariable("FAKE_ACK_COMMAND") is { Length: > 0 } command)
            {
                var psi = new ProcessStartInfo(command) { UseShellExecute = false, InheritedHandles = [] };
                psi.ArgumentList.Add(status);
                psi.ArgumentList.Add(note);
                using var p = Process.Start(psi)!;
                p.WaitForExit();
            }

            if (Environment.GetEnvironmentVariable("FAKE_ACK_BOARD") == "1")
            {
                BoardAck(status, note);
            }
        }

        /// <summary>CB-513: a line on stderr, and in the FAKE_LOG file when set (the chaos suite reads it on a failure).</summary>
        internal static void Log(string line)
        {
            Console.Error.WriteLine("fake-agent: " + line);
            if (Environment.GetEnvironmentVariable("FAKE_LOG") is { Length: > 0 } path)
            {
                try
                {
                    File.AppendAllText(path, $"{DateTime.UtcNow:HH:mm:ss.fff} {line}{Environment.NewLine}");
                }
                catch (IOException)
                {
                    // best effort
                }
            }
        }

        /// <summary>CB-513: the board ack a supervised run makes, over the board's MCP endpoint with the task token.</summary>
        private static void BoardAck(string status, string note)
        {
            var url = Environment.GetEnvironmentVariable("COORDBOARD_MCP_URL");
            var token = Environment.GetEnvironmentVariable("COORDBOARD_AGENT_TOKEN");
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
            {
                Log("FAKE_ACK_BOARD is set but COORDBOARD_MCP_URL or COORDBOARD_AGENT_TOKEN is not");
                return;
            }

            var body = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "board_ack", arguments = new { outcome = status, summary = note } },
            });
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, url)
                {
                    Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.ParseAdd("application/json");
                req.Headers.Accept.ParseAdd("text/event-stream");
                using var res = http.Send(req);
                using var reader = new StreamReader(res.Content.ReadAsStream());
                Log($"board_ack {(int)res.StatusCode}: {reader.ReadToEnd().ReplaceLineEndings(" ")}");
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or IOException)
            {
                Log($"board_ack failed: {e.Message}");
            }
        }

        public int Result(bool ok, string text)
        {
            Emit(new { type = "result", subtype = ok ? "success" : "error", is_error = !ok, result = text, session_id = session, total_cost_usd = 0m });
            return ok ? 0 : 1;
        }

        private static void Git(params string[] args)
        {
            // .NET 11: capture stdout and stderr together; a child writing a lot to either stream cannot deadlock.
            var psi = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                InheritedHandles = [],
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            var result = Process.RunAndCaptureText(psi, TimeSpan.FromSeconds(30));
            if (result.ExitStatus.ExitCode != 0)
            {
                Console.Error.WriteLine($"fake-agent: git {string.Join(' ', args)} failed: {result.StandardError.Trim()}");
                Environment.Exit(3);
            }
        }
    }
}
