using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Coord.Client.Tests;

/// <summary>CB-545: board pushes reach a live Kilo session as one prompt, posted when the session is idle.</summary>
public sealed class KiloSessionPusherTests
{
    private static readonly CredentialName Key = CredentialKeys.KiloSessionPassword("BIM", "kilo-dev");
    private static readonly KiloSessionTarget Target = new("kilo-dev", 47800, @"D:\work\kilo-dev", Key);

    /// <summary>A fake <c>kilo serve</c>: a session list with token counts, a status the test sets, and the prompts it got.</summary>
    private sealed class FakeKilo : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<string> _sessions = ["ses_1", "ses_0"];

        public volatile string Status = "idle";
        public bool Down;
        public string Password = "pw-1";
        public string? Event;
        public TaskCompletionSource<bool>? EventGate;
        private int _eventRequests;
        public int EventRequests => Volatile.Read(ref _eventRequests);
        public HttpStatusCode PromptStatus = HttpStatusCode.NoContent;
        public long InputTokens;
        public long CacheReadTokens;
        public long OutputTokens;
        public int Messages; // CB-705: how many messages the conversation has (0 = the first prompt has not run)
        public string? ListProvider; // CB-705: the session's model in the session list
        public string? ListModel;
        public string? AssistantProvider; // CB-705: the last assistant message's model
        public string? AssistantModel;
        public string? ProvidersJson; // CB-727: GET /config/providers (null: not found)
        public string? PermissionsJson; // CB-1587: GET /permission (null: not found, an older Kilo)
        public string NewSessionId { get; set; } = "ses_new";
        public HttpStatusCode CreateStatus = HttpStatusCode.OK; // CB-1584: POST /session refused when not OK

        public void ClearSessions()
        {
            lock (_gate)
            {
                _sessions.Clear();
            }
        }
        public int Created { get; private set; }
        public ConcurrentQueue<string> Prompts { get; } = new();
        public ConcurrentQueue<string> PromptSessions { get; } = new();
        public ConcurrentQueue<string> Paths { get; } = new();
        public HttpStatusCode SummarizeStatus = HttpStatusCode.OK; // CB-754: POST /session/{id}/summarize
        public long? TokensAfterSummary; // the conversation's size once compacted (null: unchanged)
        public ConcurrentQueue<string> Summaries { get; } = new(); // "session body" per summarize call
        public bool NoTui; // CB-753: an older Kilo or no window attached: the TUI endpoints are not there
        public ConcurrentQueue<string> Selected { get; } = new(); // POST /tui/select-session bodies
        public ConcurrentQueue<string> Toasts { get; } = new(); // POST /tui/show-toast bodies

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down)
            {
                throw new HttpRequestException("connection refused");
            }

            var auth = request.Headers.Authorization?.Parameter;
            if (auth != Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{Password}")))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var path = request.RequestUri!.AbsolutePath;
            Paths.Enqueue(request.RequestUri.PathAndQuery);
            if (path == "/session" && request.Method == HttpMethod.Post)
            {
                if (CreateStatus != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(CreateStatus);
                }

                lock (_gate)
                {
                    Created++;
                    _sessions.Insert(0, NewSessionId);
                }

                return Json($$"""{"id":"{{NewSessionId}}"}""");
            }

            if (path == "/session")
            {
                string[] ids;
                lock (_gate)
                {
                    ids = [.. _sessions];
                }

                return Json("[" + string.Join(",", ids.Select(id =>
                    "{\"id\":\"" + id + "\",\"tokens\":{\"input\":" + InputTokens + ",\"output\":" + OutputTokens
                    + ",\"cache\":{\"read\":" + CacheReadTokens + ",\"write\":0}}" + ModelJson(id) + "}")) + "]");
            }

            // CB-705: the messages of a conversation decide the first prompt and name the model it runs.
            if (path.StartsWith("/session/", StringComparison.Ordinal) && path.EndsWith("/message", StringComparison.Ordinal))
            {
                var count = Messages;
                var items = Enumerable.Range(0, count).Select(i =>
                {
                    var assistant = i == count - 1 && AssistantProvider is not null;
                    return assistant
                        ? "{\"info\":{\"role\":\"assistant\",\"providerID\":\"" + AssistantProvider + "\",\"modelID\":\"" + AssistantModel + "\"}}"
                        : "{\"info\":{\"role\":\"user\"}}";
                });
                return Json("[" + string.Join(",", items) + "]");
            }

            if (path == "/config/providers")
            {
                return ProvidersJson is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(ProvidersJson);
            }

            if (path == "/permission")
            {
                return PermissionsJson is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(PermissionsJson);
            }

            if (path == "/session/status")
            {
                return Json(Status == "idle" ? "{}" : "{\"ses_1\":{\"type\":\"" + Status + "\"}}");
            }

            if (path is "/tui/select-session" or "/tui/show-toast")
            {
                if (NoTui) return new HttpResponseMessage(HttpStatusCode.NotFound);
                (path == "/tui/select-session" ? Selected : Toasts).Enqueue(await request.Content!.ReadAsStringAsync(ct));
                return Json("true");
            }

            if (path.StartsWith("/session/", StringComparison.Ordinal) && path.EndsWith("/summarize", StringComparison.Ordinal))
            {
                Summaries.Enqueue(path.Split('/')[2] + " " + await request.Content!.ReadAsStringAsync(ct));
                if (SummarizeStatus == HttpStatusCode.OK && TokensAfterSummary is { } after)
                {
                    InputTokens = after; CacheReadTokens = 0; OutputTokens = 0;
                }

                return SummarizeStatus == HttpStatusCode.OK ? Json("true") : new HttpResponseMessage(SummarizeStatus);
            }

            if (path.StartsWith("/session/", StringComparison.Ordinal) && path.EndsWith("/prompt_async", StringComparison.Ordinal))
            {
                return await Prompt(request, path.Split('/')[2], ct);
            }

            return path == "/event"
                ? await Events(ct)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private async Task<HttpResponseMessage> Events(CancellationToken ct)
        {
            Interlocked.Increment(ref _eventRequests);
            if (EventGate is { } gate)
            {
                await gate.Task.WaitAsync(ct); // keeps the stream open until the test releases it
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Event ?? "", Encoding.UTF8, "text/event-stream") };
        }

        private string ModelJson(string id) =>
            ListProvider is null || ListModel is null
                ? ""
                : ",\"model\":{\"id\":\"" + ListModel + "\",\"providerID\":\"" + ListProvider + "\",\"variant\":\"default\"}";

        private async Task<HttpResponseMessage> Prompt(HttpRequestMessage request, string session, CancellationToken ct)
        {
            Prompts.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            PromptSessions.Enqueue(session);
            Messages++; // the prompt starts the conversation's first turn
            return new HttpResponseMessage(PromptStatus);
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static (KiloSessionPusher Pusher, FakeKilo Kilo, CredentialVault Store) Make(TimeSpan[]? retryDelays = null)
    {
        var store = CredentialVault.InMemory();
        store.SetStringAsync(Key, "pw-1").GetAwaiter().GetResult();
        var kilo = new FakeKilo();
        var pusher = new KiloSessionPusher(store, new ActivityLog(TimeProvider.System), TimeProvider.System, kilo) { PollEvery = TimeSpan.FromMilliseconds(20), RetryDelays = retryDelays ?? [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)] };
        return (pusher, kilo, store);
    }

    private static Func<CancellationToken, Task<WakePeek?>> Open(string? fingerprint, params WakeItem[] items) =>
        _ => Task.FromResult(fingerprint is null ? null : new WakePeek(fingerprint, false, false, items, Math.Max(items.Length, 0)));

    [Fact]
    public async Task An_idle_session_gets_one_prompt_in_its_latest_conversation()
    {
        var (pusher, kilo, _) = Make();

        await pusher.NotifyAsync(Target, Open("fp-1"));

        kilo.Prompts.Count.ShouldBe(1);
        kilo.Prompts.Single().ShouldContain("board_inbox");
        kilo.Paths.ShouldContain(p => p.StartsWith("/session?", StringComparison.Ordinal) && p.Contains("directory=", StringComparison.Ordinal));
        pusher.LastError("kilo-dev").ShouldBeNull();
        pusher.LastPushedAt("kilo-dev").ShouldNotBeNull();
    }

    [Fact]
    public async Task A_session_with_no_conversation_gets_one_from_the_client_and_the_push_runs_in_it()
    {
        // CB-1584: kilo serve without a conversation stayed push-failed ("type in it once") even with no window to type in.
        var (pusher, kilo, _) = Make();
        kilo.ClearSessions();
        kilo.NewSessionId = "ses_first";

        await pusher.NotifyAsync(Target, Open("fp-1"));

        kilo.Created.ShouldBe(1);
        kilo.Paths.ShouldContain(p => p.StartsWith("/session?directory=", StringComparison.Ordinal));
        kilo.Prompts.Count.ShouldBe(1);
        kilo.PromptSessions.ShouldAllBe(s => s == "ses_first");
        pusher.LastError("kilo-dev").ShouldBeNull();
    }

    [Fact]
    public async Task A_session_with_no_conversation_and_nothing_new_is_left_as_it_is()
    {
        var (pusher, kilo, _) = Make();
        kilo.ClearSessions();

        await pusher.NotifyAsync(Target, Open(null));

        kilo.Created.ShouldBe(0);
        kilo.Prompts.ShouldBeEmpty();
        pusher.LastError("kilo-dev").ShouldBeNull();
    }

    [Fact]
    public async Task When_the_first_conversation_cannot_be_started_the_error_names_the_attach_command()
    {
        var (pusher, kilo, _) = Make();
        kilo.ClearSessions();
        kilo.CreateStatus = HttpStatusCode.InternalServerError;

        await pusher.NotifyAsync(Target, Open("fp-1"));

        kilo.Prompts.ShouldBeEmpty();
        pusher.LastError("kilo-dev").ShouldBe(
            "the Kilo session has no conversation and the client could not start one: open it with `coordboard-client kilo-session kilo-dev --attach` and type in it once");
    }

    [Fact]
    public async Task A_pushed_prompt_names_the_open_work_and_never_a_message_body()
    {
        // CB-613: the prompt names the kind, card, sender and the card's own title; no message text reaches it.
        var (pusher, kilo, _) = Make();

        await pusher.NotifyAsync(Target, Open("fp-1",
            new WakeItem("review", "high", "kilo-dev-4", "CB-594", "Tighten the review gate"),
            new WakeItem("ask", "normal", "claude-ba", "CB-610", "Fix the flaky test")));

        kilo.Prompts.Count.ShouldBe(1);
        var body = kilo.Prompts.Single();
        body.ShouldContain("[coordboard] 2 items:");
        body.ShouldContain("high review CB-594 (kilo-dev-4): Tighten the review gate");
        body.ShouldContain("ask CB-610 (claude-ba): Fix the flaky test");
        body.ShouldContain("board_inbox");
    }

    [Fact]
    public async Task A_stopped_board_says_only_stop_and_no_claim_hint()
    {
        var (pusher, kilo, _) = Make();

        await pusher.NotifyAsync(Target, _ => Task.FromResult<WakePeek?>(new WakePeek("fp-stop", false, true,
            [new WakeItem("ask", "high", "claude-ba", "CB-1", "ignored")], 1)));

        var body = kilo.Prompts.Single();
        body.ShouldContain("[coordboard] STOP:");
        body.ShouldNotContain("board_inbox");
        body.ShouldNotContain("task_claim");
    }

    [Fact]
    public async Task A_busy_session_gets_the_pushes_once_after_its_turn_ends()
    {
        var (pusher, kilo, _) = Make();
        kilo.Status = "busy";

        var first = pusher.NotifyAsync(Target, Open("fp-1"));
        var second = pusher.NotifyAsync(Target, Open("fp-1"));
        await Task.Delay(150);
        kilo.Prompts.ShouldBeEmpty(); // never into a running turn
        kilo.Status = "idle";
        await Task.WhenAll(first, second);

        kilo.Prompts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Nothing_open_for_the_agent_posts_no_prompt_and_the_same_open_work_is_not_posted_twice()
    {
        var (pusher, kilo, _) = Make();

        await pusher.NotifyAsync(Target, Open(null));
        kilo.Prompts.ShouldBeEmpty();

        await pusher.NotifyAsync(Target, Open("fp-1"));
        await pusher.NotifyAsync(Target, Open("fp-1")); // the session already got a prompt for this open work
        kilo.Prompts.Count.ShouldBe(1);

        await pusher.NotifyAsync(Target, Open("fp-2")); // new work
        kilo.Prompts.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_wrong_password_or_a_server_that_is_down_is_recorded_and_nothing_is_lost_silently()
    {
        var (pusher, kilo, _) = Make();
        kilo.Password = "other";

        await pusher.NotifyAsync(Target, Open("fp-1"));
        pusher.LastError("kilo-dev").ShouldNotBeNull().ShouldContain("refused the password");

        kilo.Password = "pw-1";
        kilo.Down = true;
        await pusher.NotifyAsync(Target, Open("fp-1"));
        pusher.LastError("kilo-dev").ShouldNotBeNull().ShouldContain("can't be reached");

        kilo.Down = false; // the next push delivers it
        await pusher.NotifyAsync(Target, Open("fp-1"));
        kilo.Prompts.Count.ShouldBe(1);
        pusher.LastError("kilo-dev").ShouldBeNull();
    }

    [Fact]
    public async Task No_stored_password_says_how_to_start_the_session()
    {
        var (pusher, kilo, store) = Make();
        await store.DeleteAsync(Key);

        await pusher.NotifyAsync(Target, Open("fp-1"));

        kilo.Prompts.ShouldBeEmpty();
        pusher.LastError("kilo-dev").ShouldNotBeNull().ShouldContain("coordboard-client kilo-session kilo-dev");
    }

    [Fact]
    public async Task The_live_state_of_a_registered_session_is_read_from_kilo_for_the_report()
    {
        // CB-693: the client reports what the session is doing (a turn running or between turns), not a default.
        var (pusher, kilo, _) = Make();

        await pusher.RefreshAsync([Target]);
        pusher.IsBusy("kilo-dev").ShouldBe(false);

        kilo.Status = "busy";
        await pusher.RefreshAsync([Target]);
        pusher.IsBusy("kilo-dev").ShouldBe(true);

        kilo.Status = "retry";
        await pusher.RefreshAsync([Target]);
        pusher.IsBusy("kilo-dev").ShouldBe(true);

        kilo.Status = "idle";
        await pusher.RefreshAsync([Target]);
        pusher.IsBusy("kilo-dev").ShouldBe(false);

        // A session that cannot be reached has no known state, and that is not a push failure.
        kilo.Down = true;
        await pusher.RefreshAsync([Target]);
        pusher.IsBusy("kilo-dev").ShouldBeNull();
        pusher.LastError("kilo-dev").ShouldBeNull();
    }

    [Fact]
    public async Task CB1587_a_busy_turn_waiting_on_a_permission_prompt_is_read_for_the_report()
    {
        var (pusher, kilo, _) = Make();
        kilo.Status = "busy";
        kilo.PermissionsJson = """
            [{"id":"per_9","sessionID":"ses_0","permission":"edit","patterns":["a.cs"],"metadata":{},"always":[]},
             {"id":"per_1","sessionID":"ses_1","permission":"bash","patterns":["git push","git pull"],"metadata":{},"always":["git *"]}]
            """;

        await pusher.RefreshAsync([Target]);

        // Only the prompt of the live conversation (ses_1) counts, not one of an older conversation.
        var prompt = pusher.PendingPermission("kilo-dev").ShouldNotBeNull();
        prompt.Id.ShouldBe("per_1");
        prompt.Permission.ShouldBe("bash");
        pusher.PendingPermissionText("kilo-dev").ShouldBe("bash: git push, git pull");
        pusher.IsBusy("kilo-dev").ShouldBe(true);

        // Answered: the list is empty and the turn runs on.
        kilo.PermissionsJson = "[]";
        await pusher.RefreshAsync([Target]);
        pusher.PendingPermission("kilo-dev").ShouldBeNull();
        pusher.IsBusy("kilo-dev").ShouldBe(true);

        // Between turns nothing is asked: no prompt is reported even if the list still names one.
        kilo.PermissionsJson = """[{"id":"per_1","sessionID":"ses_1","permission":"bash","patterns":[],"metadata":{},"always":[]}]""";
        kilo.Status = "idle";
        await pusher.RefreshAsync([Target]);
        pusher.PendingPermission("kilo-dev").ShouldBeNull();

        // A session that cannot be reached forgets the prompt with its state.
        kilo.Status = "busy";
        await pusher.RefreshAsync([Target]);
        pusher.PendingPermissionText("kilo-dev").ShouldBe("bash");
        kilo.Down = true;
        await pusher.RefreshAsync([Target]);
        pusher.PendingPermission("kilo-dev").ShouldBeNull();
        pusher.IsBusy("kilo-dev").ShouldBeNull();
    }

    [Theory]
    [InlineData(null)] // an older Kilo with no GET /permission
    [InlineData("{\"not\":\"a list\"}")]
    [InlineData("not json")]
    [InlineData("[{\"id\":\"per_1\"},{\"sessionID\":\"ses_1\",\"permission\":\"bash\"}]")]
    public async Task CB1587_no_or_odd_permission_list_reads_as_no_prompt_and_keeps_the_busy_state(string? list)
    {
        var (pusher, kilo, _) = Make();
        kilo.Status = "busy";
        kilo.PermissionsJson = list;

        await pusher.RefreshAsync([Target]);

        pusher.PendingPermission("kilo-dev").ShouldBeNull();
        pusher.IsBusy("kilo-dev").ShouldBe(true);
    }

    [Fact]
    public async Task No_stored_password_leaves_the_session_state_unknown()
    {
        var (pusher, _, store) = Make();
        await store.DeleteAsync(Key);

        await pusher.RefreshAsync([Target]);

        pusher.IsBusy("kilo-dev").ShouldBeNull();
        pusher.LastError("kilo-dev").ShouldBeNull();
    }

    [Fact]
    public async Task A_wake_of_an_agent_with_a_kilo_session_is_pushed_into_it_and_claims_nothing()
    {
        using var h = new HostHarness(cfg => cfg.Agents["kilo-dev"] = new AgentLocalConfig { KiloSessionPort = 47800, AttachedOnly = true, WorkDir = @"D:\work\kilo-dev" });
        h.AddAgent("kilo-dev");
        var (pusher, kilo, _) = Make();
        h.Host.SessionPusher = pusher;
        h.Api.ClaimFactory = r => r.Max == 0
            ? new ClaimResponse([], null, "fp-open", null, false) // the peek: something is open
            : throw new InvalidOperationException("a kilo session wake must not claim");

        var result = await h.Host.WakeAsync("kilo-dev", "push");

        result.Outcome.ShouldBe(WakeOutcome.Pushed);
        await WaitFor(() => !kilo.Prompts.IsEmpty);
        h.Runner.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_CLI_secret_registers_and_ends_a_kilo_session_through_the_running_client()
    {
        var api = new FakeServerApi();
        api.AgentList.Add(new AgentInfo(Guid.NewGuid(), "kilo-dev", "Kilo", "kilo-code", null, ["builder"], false, false, null));
        var config = new ConfigStore(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceId = Guid.NewGuid() });
        var store = CredentialVault.InMemory();
        var app = ClientApp.Build([], new ClientOverrides
        {
            Config = config,
            CredentialStore = store,
            ServerApi = api,
            Clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(HostHarness.Start),
            ProcessRunner = new FakeProcessRunner(),
            Admin = new Coordboard.Client.Local.LocalAdmin("admin-secret", "cli-secret"),
            RunWorker = false,
            ConfigureWebHost = w => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.UseTestServer(w),
        });
        await app.StartAsync();
        try
        {
            var host = app.Services.GetRequiredService<AgentHost>();
            host.SyncAgents(api.AgentList);
            using var http = Microsoft.AspNetCore.TestHost.HostBuilderTestServerExtensions.GetTestClient(app);
            http.BaseAddress = new Uri("http://127.0.0.1:7788");
            const string Path = "/api/local/agents/kilo-dev/kilo-session";

            using (var wrong = new HttpRequestMessage(HttpMethod.Post, Path + "?port=47900"))
            {
                wrong.Headers.Add(Coordboard.Client.Local.LocalAdmin.CliHeader, "wrong");
                ((int)(await http.SendAsync(wrong)).StatusCode).ShouldBeInRange(401, 403);
            }

            // CB-1676: two agents cannot register the same Kilo port.
            config.Current.Agents["kilo-2"] = new AgentLocalConfig { KiloSessionPort = 47905 };
            using (var shared = new HttpRequestMessage(HttpMethod.Post, Path + "?port=47905"))
            {
                shared.Headers.Add(Coordboard.Client.Local.LocalAdmin.CliHeader, "cli-secret");
                using var res = await http.SendAsync(shared);
                res.StatusCode.ShouldBe(HttpStatusCode.Conflict);
                (await res.Content.ReadAsStringAsync()).ShouldContain("already registered for kilo-2");
            }

            using (var register = new HttpRequestMessage(HttpMethod.Post, Path + "?port=47900"))
            {
                register.Headers.Add(Coordboard.Client.Local.LocalAdmin.CliHeader, "cli-secret");
                using var res = await http.SendAsync(register);
                res.StatusCode.ShouldBe(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
                var password = await store.GetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-dev"));
                password.ShouldNotBeNullOrEmpty();
                (await res.Content.ReadAsStringAsync()).ShouldContain(password!);
            }

            // CB-1676: a second kilo-session for the same agent while the first is still starting/running is refused.
            using (var second = new HttpRequestMessage(HttpMethod.Post, Path + "?port=47901"))
            {
                second.Headers.Add(Coordboard.Client.Local.LocalAdmin.CliHeader, "cli-secret");
                using var res = await http.SendAsync(second);
                res.StatusCode.ShouldBe(HttpStatusCode.Conflict);
                (await res.Content.ReadAsStringAsync()).ShouldContain("already has a Kilo session");
            }

            config.Current.Agents["kilo-dev"].KiloSessionPort.ShouldBe(47900);
            config.Current.Agents["kilo-dev"].AttachedOnly.ShouldBeFalse("ending the session must leave the agent as it was");
            host.IsAttachedOnly("kilo-dev").ShouldBeTrue("the client never starts a run while the person drives the session");
            host.KiloSession("kilo-dev").ShouldNotBeNull();

            using (var end = new HttpRequestMessage(HttpMethod.Delete, Path))
            {
                end.Headers.Add(Coordboard.Client.Local.LocalAdmin.CliHeader, "cli-secret");
                (await http.SendAsync(end)).StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            config.Current.Agents["kilo-dev"].KiloSessionPort.ShouldBeNull();
            host.IsAttachedOnly("kilo-dev").ShouldBeFalse("a client-run agent is run by the client again");
            (await store.GetStringAsync(CredentialKeys.KiloSessionPassword("BIM", "kilo-dev"))).ShouldBeNull();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_port_in_use_is_refused_before_anything_is_registered()
    {
        // CB-558: kilo serve could not bind a taken port, and the TUI would attach to whoever holds it.
        var holder = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;
            KiloSessionCommand.PortInUse(port).ShouldBeTrue();
            var error = new StringWriter();
            var code = await KiloSessionCommand.ExecuteAsync(["kilo-dev", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--kilo", "kilo"],
                new ConfigStore(null, new ClientConfig()), TextWriter.Null, error);
            code.ShouldBe(2);
            error.ToString().ShouldContain($"port {port} is in use: pass --port");
        }
        finally
        {
            holder.Stop();
        }
    }

    [Fact]
    public async Task A_conversation_past_the_token_budget_is_replaced_before_the_push()
    {
        // CB-675: kilo-dev's conversation filled to the model's input limit; the push must not make it worse.
        var (pusher, kilo, _) = Make();
        kilo.InputTokens = 80_000;
        kilo.CacheReadTokens = 10_000;
        kilo.OutputTokens = 5_000; // 95k, past a 90k budget
        string? reason = null;

        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), null, 90_000,
            (r, _, _) => { reason = r; return Task.CompletedTask; }));

        kilo.Created.ShouldBe(1);
        kilo.PromptSessions.Single().ShouldBe("ses_new");
        reason.ShouldNotBeNull().ShouldContain("context tokens");
    }

    [Fact]
    public async Task Two_pushes_with_no_card_ever_in_progress_keep_one_conversation()
    {
        // CB-675 review r1: a PM or a reviewer answering messages must keep the thread it is answering.
        var (pusher, kilo, _) = Make();
        kilo.InputTokens = 1_000;
        var push = new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>(null), 0);

        await pusher.NotifyAsync(Target, push);
        await pusher.NotifyAsync(Target, push with { OpenWork = Open("fp-2") });

        kilo.Created.ShouldBe(0);
        kilo.PromptSessions.ShouldBe(["ses_1", "ses_1"]);
    }

    [Fact]
    public async Task A_finished_card_resets_once_and_the_next_idle_push_keeps_the_new_conversation()
    {
        var (pusher, kilo, _) = Make();
        pusher.SetConversation(Target.Handle, "fresh"); // CB-754: the CB-675 behaviour is the fresh setting now
        kilo.InputTokens = 1_000;
        string? card = "CB-123";
        string? reason = null;
        var report = (string r, string? c, CancellationToken _) => { reason = r; return Task.CompletedTask; };

        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>(card), 0, report));
        card = null;
        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-2"), _ => Task.FromResult<string?>(card), 0, report));
        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-3"), _ => Task.FromResult<string?>(card), 0, report));

        kilo.Created.ShouldBe(1, "only the transition out of the card resets");
        kilo.PromptSessions.ShouldBe(["ses_1", "ses_new", "ses_new"]);
        reason.ShouldNotBeNull().ShouldContain("CB-123");
        // CB-753: the window follows the fresh conversation once, with its banner.
        kilo.Selected.ShouldHaveSingleItem().ShouldContain("\"sessionID\":\"ses_new\"");
        // CB-2017: the first push had its own note; the later ones say the same, so only the banner follows it.
        kilo.Toasts.Count.ShouldBe(2);
        kilo.Toasts.Last().ShouldContain("Started a fresh conversation for CB-123 (the previous one finished its card)");
    }

    [Fact]
    public async Task A_busy_session_over_budget_is_not_replaced_until_its_turn_ends_then_gets_one_fresh_conversation()
    {
        // CB-675 review r2: replacing before the busy wait prompted a fresh conversation while the old turn still ran
        // in the same worktree (two turns at once).
        var (pusher, kilo, _) = Make();
        kilo.Status = "busy";
        kilo.InputTokens = 95_000;

        var task = pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), null, 90_000, (_, _, _) => Task.CompletedTask));
        await Task.Delay(150);
        kilo.Created.ShouldBe(0);
        kilo.Prompts.ShouldBeEmpty();

        kilo.Status = "idle";
        await task;

        kilo.Created.ShouldBe(1);
        kilo.PromptSessions.Single().ShouldBe("ses_new");
    }

    [Fact]
    public async Task A_turn_that_settles_the_work_posts_no_stale_prompt()
    {
        // CB-675 review r2 (SHOULD): the prompt is built from the peek made after the turn, not before it.
        var (pusher, kilo, _) = Make();
        kilo.Status = "busy";
        WakePeek? open = new("fp-1", false, false, [new WakeItem("ask", "normal", "claude-ba", "CB-1", "a question")], 1);

        var task = pusher.NotifyAsync(Target, new KiloPushContext(_ => Task.FromResult<WakePeek?>(open)));
        for (var i = 0; i < 100 && !kilo.Paths.Any(p => p == "/session/status"); i++) await Task.Delay(20);
        open = null;
        kilo.Status = "idle";
        await task;

        kilo.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_card_in_progress_under_the_budget_keeps_its_conversation()
    {
        var (pusher, kilo, _) = Make();
        kilo.InputTokens = 1_000;

        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>("CB-123"), 90_000));

        kilo.Created.ShouldBe(0);
        kilo.PromptSessions.Single().ShouldBe("ses_1");
    }

    [Fact]
    public async Task A_context_overflow_error_is_not_retried_and_starts_a_fresh_conversation_with_the_card()
    {
        // CB-675: CB-644 kept retrying "continue CB-662" into "Range of input length"; that can never work.
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        pusher.SetConversation(Target.Handle, "fresh");
        kilo.InputTokens = 900_000;
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"Range of input length should be [1, 1048576]\"}}}\n\n";
        string? reason = null;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-123"), (_, _, _) => Task.CompletedTask,
            (r, _, _) => { reason = r; return Task.CompletedTask; });
        for (var i = 0; i < 100 && kilo.Prompts.IsEmpty; i++) await Task.Delay(20);
        await Task.Delay(150);

        kilo.Created.ShouldBe(1, "a fresh conversation, not three retries");
        kilo.Prompts.Count.ShouldBe(1);
        kilo.PromptSessions.Single().ShouldBe("ses_new");
        using (var doc = System.Text.Json.JsonDocument.Parse(kilo.Prompts.Single()))
        {
            var text = doc.RootElement.GetProperty("parts")[0].GetProperty("text").GetString()!;
            text.ShouldContain("CB-123");
            text.ShouldContain(Target.WorkDir!);
            text.ShouldContain("git status");
        }
        reason.ShouldNotBeNull().ShouldContain("input limit");
        kilo.Selected.ShouldHaveSingleItem().ShouldContain("ses_new"); // CB-753
        kilo.Toasts.ShouldHaveSingleItem().ShouldContain("Started a fresh conversation for CB-123 (the previous one was full)");
    }

    [Fact]
    public async Task A_window_that_cannot_follow_does_not_stop_the_push()
    {
        // CB-753: an older Kilo (no TUI control endpoints) or no attached window: the fresh conversation still gets its prompt.
        var (pusher, kilo, _) = Make();
        pusher.SetConversation(Target.Handle, "fresh");
        kilo.NoTui = true;
        kilo.InputTokens = 95_000;

        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), null, 90_000, (_, _, _) => Task.CompletedTask));

        kilo.Created.ShouldBe(1);
        kilo.PromptSessions.ShouldBe(["ses_new"]);
        kilo.Selected.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_used_up_provider_quota_is_reported_as_a_limit_with_its_reset_and_never_resumed()
    {
        // CB-767: on 2026-12-04 the Alibaba token plan ran out; the watch kept resuming "continue CB-759" into the same wall.
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        // The pusher runs on the real clock and a reset more than a month away is not believed (CB-3822), so the date moves along.
        var reset = DateTimeOffset.UtcNow.AddDays(9);
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"AI_APICallError: Your token-plan 1-month quota has been exhausted. The quota will reset at "
            + reset.ToString("MM-dd", System.Globalization.CultureInfo.InvariantCulture) + " 16:00:00 UTC.\"}}}\n\n";
        (string? Card, string Error, DateTimeOffset Until)? limited = null;
        var errored = false;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-759"), (_, _, _) => { errored = true; return Task.CompletedTask; },
            reportLimit: (card, error, until, _) => { limited = (card, error, until); return Task.CompletedTask; });
        for (var i = 0; i < 100 && limited is null; i++) await Task.Delay(20);
        await Task.Delay(150);

        var hit = limited.ShouldNotBeNull();
        hit.Card.ShouldBe("CB-759");
        hit.Error.ShouldContain("quota has been exhausted");
        (hit.Until.Month, hit.Until.Day, hit.Until.Hour, hit.Until.Offset).ShouldBe((reset.Month, reset.Day, 16, TimeSpan.Zero));
        kilo.Prompts.ShouldBeEmpty("no continue prompt into a used-up quota");
        kilo.Created.ShouldBe(0, "no fresh conversation either");
        errored.ShouldBeFalse();
    }

    [Fact]
    public async Task Compact_mode_keeps_the_conversation_when_a_card_is_finished()
    {
        // CB-754: the default keeps one conversation per agent: the next card is prompted into the same one.
        var (pusher, kilo, _) = Make();
        pusher.Compacts(Target.Handle).ShouldBeTrue();
        kilo.InputTokens = 1_000;
        string? card = "CB-123";
        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>(card), 0));
        card = null;
        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-2"), _ => Task.FromResult<string?>(card), 0));

        kilo.Created.ShouldBe(0);
        kilo.Summaries.ShouldBeEmpty();
        kilo.PromptSessions.ShouldBe(["ses_1", "ses_1"]);
    }

    [Fact]
    public async Task Compact_mode_compacts_past_the_budget_with_the_sessions_model_once_and_stays_in_the_conversation()
    {
        var (pusher, kilo, _) = Make();
        pusher.SetConversation(Target.Handle, "compact");
        kilo.ListProvider = "alibaba-2";
        kilo.ListModel = "glm-5.3";
        kilo.InputTokens = 610_000;
        kilo.TokensAfterSummary = 40_000;
        var compacted = new List<string>();
        var restarted = new List<string>();
        var push = new KiloPushContext(Open("fp-1"), null, 500_000, (r, _, _) => { restarted.Add(r); return Task.CompletedTask; },
            (text, _, _) => { compacted.Add(text); return Task.CompletedTask; });

        await pusher.NotifyAsync(Target, push);

        kilo.Created.ShouldBe(0);
        var call = kilo.Summaries.ShouldHaveSingleItem();
        call.ShouldStartWith("ses_1 ");
        call.ShouldContain("\"providerID\":\"alibaba-2\"");
        call.ShouldContain("\"modelID\":\"glm-5.3\"");
        kilo.PromptSessions.ShouldBe(["ses_1"]);
        compacted.ShouldHaveSingleItem().ShouldBe("compacted at 610k tokens with alibaba-2/glm-5.3");
        restarted.ShouldBeEmpty();
        kilo.Selected.ShouldBeEmpty(); // CB-753: the same conversation: the window stays, with a note
        kilo.Toasts.Count.ShouldBe(2); // CB-2017: the compaction, then the push's own note, which keeps it readable
        kilo.Toasts.ShouldAllBe(x => x.Contains("Compacted this conversation", StringComparison.Ordinal));

        // The next push into the same (now small) conversation does not compact again.
        await pusher.NotifyAsync(Target, push with { OpenWork = Open("fp-2") });
        kilo.Summaries.Count.ShouldBe(1);
        kilo.PromptSessions.ShouldBe(["ses_1", "ses_1"]);
    }

    [Fact]
    public async Task A_compaction_that_fails_falls_back_to_a_fresh_conversation_and_says_so()
    {
        var (pusher, kilo, _) = Make();
        kilo.ListProvider = "alibaba-2";
        kilo.ListModel = "glm-5.3";
        kilo.InputTokens = 610_000;
        kilo.SummarizeStatus = HttpStatusCode.InternalServerError;
        string? reason = null;

        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>("CB-9"), 500_000,
            (r, _, _) => { reason = r; return Task.CompletedTask; }));

        kilo.Summaries.Count.ShouldBe(1);
        kilo.Created.ShouldBe(1);
        kilo.PromptSessions.ShouldBe(["ses_new"]);
        reason.ShouldNotBeNull().ShouldStartWith($"could not compact {Target.Handle}'s conversation");
    }

    [Fact]
    public async Task Compact_mode_compacts_an_overflowing_conversation_and_resumes_the_card_in_it()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        kilo.ListProvider = "alibaba-2";
        kilo.ListModel = "glm-5.3";
        kilo.InputTokens = 900_000;
        kilo.TokensAfterSummary = 30_000;
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"Range of input length should be [1, 1048576]\"}}}\n\n";
        string? compacted = null;
        string? restarted = null;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-123"), (_, _, _) => Task.CompletedTask,
            (r, _, _) => { restarted = r; return Task.CompletedTask; },
            reportCompacted: (text, _, _) => { compacted = text; return Task.CompletedTask; });
        for (var i = 0; i < 100 && kilo.Prompts.IsEmpty; i++) await Task.Delay(20);
        await Task.Delay(150);

        kilo.Summaries.Count.ShouldBe(1);
        kilo.Created.ShouldBe(0, "the same conversation, compacted");
        kilo.PromptSessions.ShouldBe(["ses_1"]);
        using (var doc = System.Text.Json.JsonDocument.Parse(kilo.Prompts.Single()))
        {
            var text = doc.RootElement.GetProperty("parts")[0].GetProperty("text").GetString()!;
            text.ShouldContain("compacted");
            text.ShouldContain("CB-123");
        }

        compacted.ShouldBe("compacted at 900k tokens with alibaba-2/glm-5.3");
        restarted.ShouldBeNull();
    }

    [Theory]
    [InlineData("compact")]
    [InlineData("fresh")]
    public async Task Auto_compact_off_neither_compacts_nor_replaces_a_conversation_past_the_budget(string mode)
    {
        var (pusher, kilo, _) = Make();
        pusher.SetConversation(Target.Handle, mode);
        pusher.SetAutoCompact(Target.Handle, false);
        kilo.ListProvider = "alibaba-2";
        kilo.ListModel = "glm-5.3";
        kilo.InputTokens = 610_000;
        kilo.TokensAfterSummary = 40_000;
        var push = new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>("CB-9"), 500_000);

        await pusher.NotifyAsync(Target, push);

        kilo.Summaries.ShouldBeEmpty();
        kilo.Created.ShouldBe(0);
        kilo.PromptSessions.ShouldBe(["ses_1"]);

        // Switched on again, the next push acts on the size as before.
        pusher.SetAutoCompact(Target.Handle, true);
        await pusher.NotifyAsync(Target, push with { OpenWork = Open("fp-2") });
        (kilo.Summaries.Count + kilo.Created).ShouldBe(1);
    }

    [Fact]
    public async Task Auto_compact_off_keeps_the_fresh_conversation_per_card()
    {
        var (pusher, kilo, _) = Make();
        pusher.SetConversation(Target.Handle, "fresh");
        pusher.SetAutoCompact(Target.Handle, false);
        kilo.InputTokens = 20_000;
        string? card = "CB-9";
        var push = new KiloPushContext(Open("fp-1"), _ => Task.FromResult<string?>(card), 500_000);
        await pusher.NotifyAsync(Target, push);
        kilo.Created.ShouldBe(0);

        card = null;
        await pusher.NotifyAsync(Target, push with { OpenWork = Open("fp-2") });
        kilo.Created.ShouldBe(1);
    }

    [Fact]
    public async Task Auto_compact_off_reports_an_overflow_once_and_changes_nothing()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        pusher.SetAutoCompact(Target.Handle, false);
        kilo.ListProvider = "alibaba-2";
        kilo.ListModel = "glm-5.3";
        kilo.InputTokens = 900_000;
        // Two failed turns in the same conversation: a second push that hits the limit again is not reported again.
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"Range of input length should be [1, 1048576]\"}}}\n\n"
                     + "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"prompt is too long: 1048999 tokens > 1048576 maximum\"}}}\n\n";
        var full = new ConcurrentQueue<string>();
        var other = new ConcurrentQueue<string>();

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-123"), (_, e, _) => { other.Enqueue(e); return Task.CompletedTask; },
            (r, _, _) => { other.Enqueue(r); return Task.CompletedTask; },
            reportCompacted: (text, _, _) => { other.Enqueue(text); return Task.CompletedTask; },
            reportContextFull: (reason, card, _) => { full.Enqueue($"{card}: {reason}"); return Task.CompletedTask; });
        for (var i = 0; i < 100 && full.IsEmpty; i++) await Task.Delay(20);
        await Task.Delay(150);

        full.ShouldHaveSingleItem().ShouldStartWith("CB-123: the conversation reached the model's input limit");
        other.ShouldBeEmpty();
        kilo.Summaries.ShouldBeEmpty();
        kilo.Created.ShouldBe(0);
        kilo.Prompts.ShouldBeEmpty();
        kilo.Toasts.ShouldHaveSingleItem().ShouldContain("auto compact is off");
    }

    [Fact]
    public async Task Without_a_known_model_compaction_is_not_tried_and_a_fresh_conversation_starts()
    {
        var (pusher, kilo, _) = Make();
        kilo.InputTokens = 610_000;
        string? reason = null;

        await pusher.NotifyAsync(Target, new KiloPushContext(Open("fp-1"), null, 500_000, (r, _, _) => { reason = r; return Task.CompletedTask; }));

        kilo.Summaries.ShouldBeEmpty();
        kilo.Created.ShouldBe(1);
        reason.ShouldNotBeNull().ShouldContain("could not compact");
    }

    [Fact]
    public void An_empty_conversation_is_not_replaced_for_a_finished_card()
    {
        KiloSessionPusher.ResetReason(new KiloConversation("ses_1", 0), "CB-1", 0).ShouldBeNull();
        KiloSessionPusher.ResetReason(new KiloConversation("ses_1", 10), "CB-1", 0).ShouldNotBeNull();
        KiloSessionPusher.ResetReason(new KiloConversation("ses_1", 10), null, 0).ShouldBeNull();
        KiloSessionPusher.ResetReason(new KiloConversation("ses_1", 10), null, 90_000).ShouldBeNull();
    }

    [Fact]
    public void Only_input_window_errors_count_as_context_overflow()
    {
        KiloSessionPusher.IsContextOverflow("Range of input length should be [1, 1048576]").ShouldBeTrue();
        KiloSessionPusher.IsContextOverflow("This model's maximum context length is 1048576 tokens").ShouldBeTrue();
        KiloSessionPusher.IsContextOverflow("Connection reset by server").ShouldBeFalse();
        KiloSessionPusher.IsContextOverflow("rate limit reached").ShouldBeFalse();
    }

    [Fact]
    public async Task A_provider_error_after_a_pause_posts_no_continue_prompt()
    {
        // CB-644: a provider error that streams in after the agent was paused must not resume its turn.
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"Connection reset by server\"}}}\n\n";
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        kilo.EventGate = gate;
        var active = true;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => Task.CompletedTask,
            null, _ => Task.FromResult(active));
        await WaitFor(() => kilo.EventRequests > 0);
        active = false; // paused while the error is still on its way
        gate.SetResult(true);

        await WaitFor(() => !pusher.IsWatching("kilo-dev"));
        await Task.Delay(100);
        kilo.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_removed_agents_watcher_stops_and_its_entry_is_gone()
    {
        // CB-644: agents come and go; a live session must not leave an SSE watcher behind.
        using var h = new HostHarness(cfg => cfg.Agents["kilo-dev"] = new AgentLocalConfig { KiloSessionPort = 47800, AttachedOnly = true, WorkDir = @"D:\work\kilo-dev" });
        h.AddAgent("kilo-dev");
        var (pusher, kilo, _) = Make();
        h.Host.SessionPusher = pusher;
        h.Api.ClaimFactory = r => r.Max == 0
            ? new ClaimResponse([], null, "fp-open", null, false)
            : throw new InvalidOperationException("a kilo session wake must not claim");
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        kilo.EventGate = gate; // the stream stays open until the agent is removed

        (await h.Host.WakeAsync("kilo-dev", "push")).Outcome.ShouldBe(WakeOutcome.Pushed);
        await WaitFor(() => pusher.IsWatching("kilo-dev") && kilo.EventRequests > 0);

        h.Host.SyncAgents([]); // no longer homed here

        await WaitFor(() => !pusher.IsWatching("kilo-dev"));
        gate.SetResult(true);
    }

    [Fact]
    public async Task A_client_sync_does_not_restart_a_paused_agents_watcher_but_does_an_unpaused_one()
    {
        // CB-644: CB-693's periodic sync re-subscribes every registered session; it must not undo a pause.
        using var h = new HostHarness(cfg => cfg.Agents["kilo-dev"] = new AgentLocalConfig { KiloSessionPort = 47800, AttachedOnly = true, WorkDir = @"D:\work\kilo-dev" });
        var (pusher, kilo, _) = Make();
        h.Host.SessionPusher = pusher;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        kilo.EventGate = gate;

        h.AddAgent("kilo-dev", paused: true);

        h.Host.SubscribeKiloSessions();
        await Task.Delay(100);
        pusher.IsWatching("kilo-dev").ShouldBeFalse("a paused agent's watcher must not be restarted by a client sync");
        kilo.EventRequests.ShouldBe(0);

        h.AddAgent("kilo-dev"); // unpaused again, no wake
        h.Host.SubscribeKiloSessions();
        await WaitFor(() => pusher.IsWatching("kilo-dev") && kilo.EventRequests > 0);

        gate.SetResult(true);
    }

    [Fact]
    public async Task A_watcher_whose_session_password_is_gone_stops_instead_of_spinning()
    {
        // CB-644: the kilo session ended (its credential is gone): there is no stream to watch.
        var (pusher, kilo, store) = Make();
        await store.DeleteAsync(Key);

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => Task.CompletedTask);

        await WaitFor(() => !pusher.IsWatching("kilo-dev"));
        kilo.EventRequests.ShouldBe(0);
    }

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
        {
            await Task.Delay(20);
        }

        done().ShouldBeTrue();
    }

    [Theory]
    [InlineData("""{ "model": { "id": "x" } }""")]
    [InlineData("""{ "model": 42 }""")]
    [InlineData("""[ "provider/model" ]""")]
    [InlineData("""{ "model": "no-slash" }""")]
    [InlineData("""not json""")]
    public void A_kilo_json_without_a_provider_model_string_pins_nothing_and_never_throws(string json)
    {
        // CB-589 review fix (claude-main): a model that is not a string, or a root that is not an object, made GetString
        // or TryGetProperty throw InvalidOperationException, which the catch did not cover, so one bad kilo.json failed the push.
        var dir = Directory.CreateTempSubdirectory("kilo-model-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "kilo.json"), json);
            KiloSessionPusher.PinnedModel(dir).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_pushed_prompt_names_the_model_pinned_in_the_agents_kilo_json()
    {
        // CB-589: a conversation started on another model must not keep running on it after kilo.json pins a new one.
        var dir = Directory.CreateTempSubdirectory("kilo-model-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "kilo.json"), """{ "model": "alibaba-2/deepseek-v4.1-flash-1017" }""");
            var (pusher, kilo, _) = Make();

            await pusher.NotifyAsync(Target with { WorkDir = dir }, Open("fp-1"));

            kilo.Prompts.TryDequeue(out var body).ShouldBeTrue();
            using var doc = System.Text.Json.JsonDocument.Parse(body!);
            doc.RootElement.GetProperty("model").GetProperty("providerID").GetString().ShouldBe("alibaba-2");
            doc.RootElement.GetProperty("model").GetProperty("modelID").GetString().ShouldBe("deepseek-v4.1-flash-1017");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Without_a_pinned_model_the_prompt_names_none()
    {
        var (pusher, kilo, _) = Make();

        await pusher.NotifyAsync(Target with { WorkDir = null }, Open("fp-1"));

        kilo.Prompts.TryDequeue(out var body).ShouldBeTrue();
        body!.ShouldNotContain("\"model\"");
    }

    [Fact]
    public async Task The_pinned_model_starts_a_new_conversation_and_a_later_prompt_leaves_the_model_alone()
    {
        // CB-705: a model picked in the Kilo window must survive the board's next push (CB-589 named the pin every time).
        var dir = Directory.CreateTempSubdirectory("kilo-model-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "kilo.json"), """{ "model": "alibaba-2/deepseek-v4.1-flash-1017" }""");
            var (pusher, kilo, _) = Make();
            var target = Target with { WorkDir = dir };

            await pusher.NotifyAsync(target, Open("fp-1"));
            await pusher.NotifyAsync(target, Open("fp-2"));

            var bodies = kilo.Prompts.ToArray();
            bodies.Length.ShouldBe(2);
            bodies[0].ShouldContain("\"model\"");
            bodies[1].ShouldNotContain("\"model\"");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_model_already_chosen_in_the_window_is_not_replaced_by_the_pin()
    {
        // CB-705: the pin is the starting model; a session that already names another model keeps the window's choice.
        var dir = Directory.CreateTempSubdirectory("kilo-model-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "kilo.json"), """{ "model": "alibaba-2/deepseek-v4.1-flash-1017" }""");
            var (pusher, kilo, _) = Make();
            kilo.ListProvider = "alibaba-2";
            kilo.ListModel = "glm-5.3";

            await pusher.NotifyAsync(Target with { WorkDir = dir }, Open("fp-1"));

            kilo.Prompts.TryDequeue(out var body).ShouldBeTrue();
            body!.ShouldNotContain("\"model\"");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_context_reset_starts_the_fresh_conversation_on_the_pinned_model()
    {
        var dir = Directory.CreateTempSubdirectory("kilo-model-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "kilo.json"), """{ "model": "alibaba-2/deepseek-v4.1-flash-1017" }""");
            var (pusher, kilo, _) = Make();
            pusher.SetConversation(Target.Handle, "fresh"); // CB-754: a context reset is the fresh setting
            kilo.InputTokens = 95_000;

            await pusher.NotifyAsync(Target with { WorkDir = dir }, new KiloPushContext(Open("fp-1"), null, 90_000));

            kilo.PromptSessions.Single().ShouldBe("ses_new");
            kilo.Prompts.TryDequeue(out var body).ShouldBeTrue();
            body!.ShouldContain("\"model\"");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task The_model_the_session_really_runs_is_read_for_the_board()
    {
        // CB-705: the last assistant message names the model the window picked, not the one agent_connect was given.
        var (pusher, kilo, _) = Make();
        kilo.Messages = 1;
        kilo.AssistantProvider = "alibaba-2";
        kilo.AssistantModel = "glm-5.3";

        await pusher.RefreshAsync([Target]);

        pusher.CurrentModel("kilo-dev").ShouldBe("alibaba-2/glm-5.3");
    }

    [Fact]
    public async Task A_model_set_on_the_board_runs_on_the_next_turn_and_then_the_windows_choice_wins_again()
    {
        // CB-727: the board's model is named on the next prompt even when the window picked another one; it is named
        // once, and until then the board is told the new model (so the old session model does not undo the change).
        var (pusher, kilo, _) = Make();
        kilo.Messages = 3;
        kilo.ListProvider = "alibaba-2";
        kilo.ListModel = "glm-5.3";

        pusher.RequestModel("kilo-dev", "alibaba-2", "kimi-k3");
        pusher.CurrentModel("kilo-dev").ShouldBe("alibaba-2/kimi-k3");
        await pusher.NotifyAsync(Target, Open("fp-1"));
        await pusher.NotifyAsync(Target, Open("fp-2"));

        var bodies = kilo.Prompts.ToArray();
        bodies.Length.ShouldBe(2);
        bodies[0].ShouldContain("\"modelID\":\"kimi-k3\"");
        bodies[0].ShouldContain("\"providerID\":\"alibaba-2\"");
        bodies[1].ShouldNotContain("\"model\"");
    }

    [Fact]
    public async Task The_sessions_provider_models_are_read_for_the_boards_model_list()
    {
        // CB-727: the board offers the models the device's Kilo can run instead of a typed name.
        var (pusher, kilo, _) = Make();
        kilo.ProvidersJson = """{"providers":[{"id":"alibaba-2","models":{"glm-5.3":{"id":"glm-5.3"},"kimi-k3":{}}},{"id":"zai","models":[{"id":"glm-6"}]},{"models":{}}],"default":{}}""";

        await pusher.RefreshAsync([Target]);
        pusher.ModelChoices("kilo-dev").ShouldBe(["alibaba-2/glm-5.3", "alibaba-2/kimi-k3", "zai/glm-6"]);

        // A session that does not answer keeps the last list.
        kilo.ProvidersJson = null;
        await pusher.RefreshAsync([Target]);
        pusher.ModelChoices("kilo-dev")!.Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("""{"id":"ses_1","model":{"id":"glm-5.3","providerID":"alibaba-2"}}""", "alibaba-2/glm-5.3")]
    [InlineData("""{"id":"ses_1","model":{"modelID":"glm-5.3","providerID":"alibaba-2"}}""", "alibaba-2/glm-5.3")]
    [InlineData("""{"id":"ses_1","providerID":"alibaba-2","modelID":"glm-5.3"}""", "alibaba-2/glm-5.3")]
    [InlineData("""{"id":"ses_1"}""", null)]
    public void A_sessions_model_is_read_from_any_shape_kilo_names_it(string json, string? model)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        KiloSessionPusher.SessionModel(doc.RootElement).ShouldBe(model);
    }


    [Fact]
    public async Task A_tool_or_message_part_error_does_not_resume()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        kilo.Event = "data: {\"type\":\"message.part.updated\",\"properties\":{\"error\":{\"message\":\"tool failed\"}}}\n\n";

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => Task.CompletedTask);
        await Task.Delay(250);

        kilo.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_busy_session_is_not_prompted()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        kilo.Event = "data: {\"type\":\"session.error\",\"id\":\"evt-1\",\"properties\":{\"error\":{\"message\":\"Connection reset\"}}}\n\n";
        kilo.Status = "busy";

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => Task.CompletedTask);
        await Task.Delay(300);

        kilo.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_same_failure_resumes_once()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        const string eventData = "data: {\"type\":\"session.error\",\"id\":\"evt-1\",\"properties\":{\"error\":{\"message\":\"Connection reset\"}}}\n\n";
        kilo.Event = eventData + eventData;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => Task.CompletedTask);
        for (var i = 0; i < 100 && kilo.Prompts.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(100);

        kilo.Prompts.Count.ShouldBe(1);
    }
    [Fact]
    public async Task A_provider_error_resumes_the_card_turn_with_the_error()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"Connection reset by server\"}}}\n\n";
        var reported = false;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => { reported = true; return Task.CompletedTask; });
        for (var i = 0; i < 100 && kilo.Prompts.Count == 0; i++) await Task.Delay(20);

        kilo.Prompts.TryDequeue(out var body).ShouldBeTrue();
        body!.ShouldContain("continue CB-1");
        body.ShouldContain("Connection reset by server");
        reported.ShouldBeFalse();
    }

    [Fact]
    public async Task Three_failed_resumes_report_the_agent_as_errored()
    {
        var (pusher, kilo, _) = Make([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        kilo.Event = "data: {\"type\":\"session.error\",\"properties\":{\"error\":{\"message\":\"Connection reset by server\"}}}\n\n";
        kilo.PromptStatus = HttpStatusCode.InternalServerError;
        var reported = false;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => { reported = true; return Task.CompletedTask; });
        for (var i = 0; i < 200 && !reported; i++) await Task.Delay(20);

        reported.ShouldBeTrue();
        kilo.Prompts.Count.ShouldBe(3);
    }

    /// <summary>
    /// CB-3166: a clock that ends every wait at once and keeps its length; the 5 s before the watch reads the events
    /// again never end, so a test's events come once.
    /// </summary>
    private sealed class QuickClock : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Waits { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(5)) return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (dueTime > TimeSpan.Zero) Waits.Enqueue(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
        }
    }

    private static (KiloSessionPusher Pusher, FakeKilo Kilo, QuickClock Clock) MakeQuick()
    {
        var store = CredentialVault.InMemory();
        store.SetStringAsync(Key, "pw-1").GetAwaiter().GetResult();
        var kilo = new FakeKilo();
        var clock = new QuickClock();
        return (new KiloSessionPusher(store, new ActivityLog(TimeProvider.System), clock, kilo), kilo, clock);
    }

    private static string Failure(string error, string? id = null) =>
        "data: {\"type\":\"session.error\"," + (id is null ? "" : "\"id\":\"" + id + "\",")
        + "\"properties\":{\"sessionID\":\"ses_1\",\"error\":{\"message\":\"" + error + "\"}}}\n\n";

    private static string TurnClosed(string reason) =>
        "data: {\"type\":\"session.turn.close\",\"properties\":{\"sessionID\":\"ses_1\",\"reason\":\"" + reason + "\"}}\n\n";

    [Fact]
    public async Task CB3166_resumed_turns_that_all_fail_stop_after_three_and_report_the_agent_errored_once()
    {
        var (pusher, kilo, clock) = MakeQuick();
        // The first failure and the three resumed turns; two more fail later (a board push starts a turn too).
        kilo.Event = string.Concat(Enumerable.Range(1, 6).Select(i => Failure("Unable to connect", $"evt-{i}") + TurnClosed("error")));
        var errored = new ConcurrentQueue<string>();

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (card, error, _) => { errored.Enqueue($"{card}: {error}"); return Task.CompletedTask; });
        await WaitFor(() => !errored.IsEmpty);
        await Task.Delay(150);

        clock.Waits.ShouldBe([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)]);
        kilo.Prompts.Count.ShouldBe(3);
        kilo.Prompts.ShouldAllBe(p => p.Contains("continue CB-1", StringComparison.Ordinal));
        errored.ShouldBe(["CB-1: Unable to connect"]);
    }

    [Fact]
    public async Task CB3166_a_second_failure_with_the_same_text_and_no_event_id_counts()
    {
        var (pusher, kilo, clock) = MakeQuick();
        kilo.Event = Failure("Unable to connect") + Failure("Unable to connect");

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => Task.CompletedTask);
        await WaitFor(() => kilo.Prompts.Count == 2);

        clock.Waits.ShouldBe([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)]);
    }

    [Fact]
    public async Task CB3166_a_turn_that_ends_well_starts_the_count_again()
    {
        var (pusher, kilo, clock) = MakeQuick();
        kilo.Event = Failure("Unable to connect", "evt-1") + TurnClosed("error") + TurnClosed("completed")
                     + Failure("Unable to connect", "evt-2") + Failure("Unable to connect", "evt-3") + Failure("Unable to connect", "evt-4");
        var errored = false;

        pusher.Watch(Target, _ => Task.FromResult<string?>("CB-1"), (_, _, _) => { errored = true; return Task.CompletedTask; });
        await WaitFor(() => kilo.Prompts.Count == 4);
        await Task.Delay(100);

        clock.Waits.ShouldBe([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)]);
        errored.ShouldBeFalse("only two resumes after the good turn had failed");
    }

    [Fact]
    public async Task CB3166_another_card_starts_the_count_again()
    {
        var (pusher, kilo, clock) = MakeQuick();
        kilo.Event = Failure("Unable to connect", "evt-1") + Failure("Unable to connect", "evt-2") + Failure("Unable to connect", "evt-3");
        var asked = 0;

        pusher.Watch(Target, _ => Task.FromResult<string?>(Interlocked.Increment(ref asked) <= 2 ? "CB-1" : "CB-2"), (_, _, _) => Task.CompletedTask);
        await WaitFor(() => kilo.Prompts.Count == 3);

        clock.Waits.ShouldBe([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1)]);
    }

    [Fact]
    public async Task CB3166_a_full_conversation_that_cannot_be_replaced_is_reported_as_that()
    {
        using var h = new HostHarness(cfg => cfg.Agents["kilo-dev"] = new AgentLocalConfig { KiloSessionPort = 47800, AttachedOnly = true, WorkDir = @"D:\work\kilo-dev" });
        h.AddAgent("kilo-dev");
        var (pusher, kilo, _) = MakeQuick();
        pusher.SetConversation(Target.Handle, "fresh");
        h.Host.SessionPusher = pusher;
        kilo.CreateStatus = HttpStatusCode.InternalServerError;
        kilo.Event = Failure("prompt is too long: 1048999 tokens > 1048576 maximum", "evt-1") + Failure("prompt is too long: 1048999 tokens > 1048576 maximum", "evt-2");

        h.Host.SubscribeKiloSessions();
        await WaitFor(() => Statuses(h).Count > 0);
        await Task.Delay(100);

        var status = Statuses(h).ShouldHaveSingleItem();
        status.ShouldContain("could not be replaced");
        status.ShouldNotContain("a fresh conversation was started");
        kilo.Created.ShouldBe(0);
        kilo.Prompts.ShouldBeEmpty();
    }

    private static List<string> Statuses(HostHarness h)
    {
        lock (h.Api.ToolCalls)
        {
            return [.. h.Api.ToolCalls.Where(c => c.Item1 == "board_status").Select(c => System.Text.Json.JsonSerializer.SerializeToElement(c.Item2).GetProperty("text").GetString()!)];
        }
    }
}
