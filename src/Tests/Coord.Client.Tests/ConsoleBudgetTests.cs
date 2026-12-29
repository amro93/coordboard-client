using System.Diagnostics;
using System.Text.Json;
using Coordboard.Client.Agents.Acp;
using Coordboard.Client.Agents.AgentConsole;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Server;

namespace Coord.Client.Tests;

/// <summary>CB-1974: the limits for the agents' console sessions on a computer, with a made-up clock and made-up sizes.</summary>
public sealed class ConsoleBudgetTests
{
    private const string A = "claude-a";
    private const string B = "claude-b";
    private const string C = "claude-c";
    private const string D = "claude-d";

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    private static TreeUse Mb(int mb) => new(mb * 1024L * 1024, 2);

    private sealed class Rig : IDisposable
    {
        public HostHarness H { get; }
        public ConsoleBudget Budget { get; }
        public ConsoleSessionManager Manager { get; }
        private readonly ConsoleSessionTests.FakeAcp _acp;

        public Rig(string? acp = null, bool waitForCancel = false)
        {
            H = new HostHarness(cfg =>
            {
                foreach (var handle in new[] { A, B, C, D })
                    cfg.Agents[handle] = new AgentLocalConfig { WorkDir = Directory.CreateTempSubdirectory("cb1974-").FullName, Acp = "fake-acp" };
                if (acp is not null) cfg.Acp = Json(acp);
            });
            foreach (var handle in new[] { A, B, C, D }) H.AddAgent(handle);
            _acp = new ConsoleSessionTests.FakeAcp { WaitForCancel = waitForCancel };
            Budget = new ConsoleBudget(H.Config, H.Clock, H.Log);
            Manager = Another();
            H.Host.AttachConsole(Manager);
        }

        public List<string?> Resumes => _acp.Resumes;

        /// <summary>The consoles of one more project on the same computer.</summary>
        public ConsoleSessionManager Another() =>
            new(_acp, H.Host, H.Config, H.LocalTokens, H.AgentTokens, H.Api, H.DeviceTokens, H.Log, H.Clock, budget: Budget);

        /// <summary>Opens a console a minute after the one before, with this much memory.</summary>
        public async Task<ConsoleSessionTests.FakeSession> OpenAsync(string handle, int mb = 100, Guid? id = null, ConsoleSessionManager? manager = null)
        {
            H.Clock.Advance(TimeSpan.FromMinutes(1));
            var opened = await (manager ?? Manager).OpenAsync(handle, id ?? Guid.NewGuid());
            opened.Status.ShouldBe("done", opened.Detail);
            var session = _acp.Session!;
            session.Use = Mb(mb);
            return session;
        }

        public Task CheckAsync()
        {
            H.Clock.Advance(ConsoleBudget.Every);
            return Budget.CheckAsync(CancellationToken.None);
        }

        public string[] Closed(string handle)
        {
            lock (H.Api.ConsoleUploads)
            {
                return [.. H.Api.ConsoleUploads.Where(u => u.Handle == handle).SelectMany(u => u.Request.Events).Where(e => e.Kind == "session.closed")
                    .Select(e => e.Data.GetProperty("reason").GetString()!)];
            }
        }

        public int Logged(string part) => H.Log.Snapshot().Count(e => e.Message.Contains(part, StringComparison.Ordinal));

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public async Task Over_the_limit_for_all_the_idlest_session_closes_and_says_why_and_how_much_it_used()
    {
        using var rig = new Rig();
        var a = await rig.OpenAsync(A, 1_400);
        var b = await rig.OpenAsync(B, 1_400);
        var c = await rig.OpenAsync(C, 1_400);
        await rig.Manager.PromptAsync(A, null, "hello", "alice"); // the oldest one was used last
        await HostHarness.Eventually(() => a.Prompts.Count == 1 && !rig.Manager.IsTurnRunning(A));

        await rig.CheckAsync();

        b.Disposed.ShouldBeTrue();
        a.Disposed.ShouldBeFalse();
        c.Disposed.ShouldBeFalse("closing one was enough");
        rig.Closed(B).ShouldHaveSingleItem().ShouldBe("the console sessions on this computer used 4.1 GB of memory together, 3.9 GB are allowed (acp.maxTotalRssMb); "
            + "this one was idle the longest and used 1.4 GB");
    }

    [Fact]
    public async Task A_running_turn_is_never_ended_for_the_limit_for_all()
    {
        using var rig = new Rig("""{"maxTotalRssMb":1000}""", waitForCancel: true);
        var a = await rig.OpenAsync(A, 900);
        var b = await rig.OpenAsync(B, 900);
        await rig.Manager.PromptAsync(A, null, "work", "alice");
        await a.PromptSeen;
        await rig.Manager.PromptAsync(B, null, "work", "alice");
        await b.PromptSeen;

        await rig.CheckAsync();
        await rig.CheckAsync();

        a.Disposed.ShouldBeFalse();
        b.Disposed.ShouldBeFalse();
        rig.Logged("each is in a turn").ShouldBe(1, "said once");
    }

    [Fact]
    public async Task An_agent_over_its_own_limit_is_closed_also_in_a_turn()
    {
        using var rig = new Rig(waitForCancel: true);
        var a = await rig.OpenAsync(A, 1_600);
        var b = await rig.OpenAsync(B, 1_500);
        await rig.Manager.PromptAsync(A, null, "work", "alice");
        await a.PromptSeen;

        await rig.CheckAsync();

        a.Disposed.ShouldBeTrue();
        b.Disposed.ShouldBeFalse("it uses as much as it may");
        rig.Closed(A).ShouldHaveSingleItem().ShouldBe("the agent and what it started used 1.6 GB of memory in 2 processes; one agent may use 1.5 GB (acp.maxTreeRssMb)");
    }

    [Fact]
    public async Task The_memory_is_read_every_30_seconds_and_not_more_often_for_several_projects()
    {
        using var rig = new Rig();
        var a = await rig.OpenAsync(A);
        await rig.CheckAsync();
        a.Use = Mb(2_000);

        await rig.Budget.CheckAsync(CancellationToken.None);
        a.Disposed.ShouldBeFalse();

        await rig.CheckAsync();
        a.Disposed.ShouldBeTrue();
    }

    [Fact]
    public async Task One_session_too_many_closes_the_idlest_one_also_of_another_project()
    {
        using var rig = new Rig();
        var other = rig.Another();
        var a = await rig.OpenAsync(A, manager: other);
        var b = await rig.OpenAsync(B);
        await rig.OpenAsync(C);

        await rig.OpenAsync(D);

        a.Disposed.ShouldBeTrue();
        b.Disposed.ShouldBeFalse();
        rig.Closed(A).ShouldHaveSingleItem().ShouldBe($"@{D}'s console needed the place: 3 sessions may be open on this computer, and this one was idle the longest; it used 100 MB");
    }

    [Fact]
    public async Task With_every_session_in_a_turn_a_new_one_is_refused_in_plain_words()
    {
        using var rig = new Rig("""{"maxSessions":1}""", waitForCancel: true);
        var a = await rig.OpenAsync(A);
        await rig.Manager.PromptAsync(A, null, "work", "alice");
        await a.PromptSeen;

        var refused = await rig.Manager.OpenAsync(B, Guid.NewGuid());

        refused.Status.ShouldBe("failed");
        refused.Detail.ShouldContain("1 console session on this computer is in the middle of a turn, and no more than 1 may be open");
        a.Disposed.ShouldBeFalse();
        rig.Manager.IsTurnRunning(A).ShouldBeTrue();

        // A refused console holds no place, and Restart of the one that is open needs no second one.
        await rig.Manager.CloseAsync(A, "test");
        await rig.OpenAsync(B);
        await rig.OpenAsync(B);
    }

    [Fact]
    public async Task The_next_prompt_after_a_close_goes_on_with_the_same_conversation()
    {
        using var rig = new Rig();
        var id = Guid.NewGuid();
        var a = await rig.OpenAsync(A, id: id);
        a.Use = Mb(2_000);
        await rig.CheckAsync();
        a.Disposed.ShouldBeTrue();

        (await rig.Manager.PromptAsync(A, id, "go on", "alice")).Status.ShouldBe("done");

        await HostHarness.Eventually(() => rig.Resumes.Count == 2);
        rig.Resumes[1].ShouldBe(a.SessionId);
        await HostHarness.Eventually(() => Reopening(rig.H.Api) is not null);
        Reopening(rig.H.Api)!.ShouldStartWith("the agent and what it started used 2.0 GB");

        static string? Reopening(FakeServerApi api)
        {
            lock (api.ConsoleUploads)
                return api.ConsoleUploads.SelectMany(u => u.Request.Events).FirstOrDefault(e => e.Kind == "session.reopening")?.Data.GetProperty("after").GetString();
        }
    }

    [Fact]
    public async Task A_system_that_does_not_tell_the_memory_is_said_once_and_nothing_is_closed_for_it()
    {
        using var rig = new Rig();
        var a = await rig.OpenAsync(A);
        a.Use = null;

        await rig.CheckAsync();
        await rig.CheckAsync();

        a.Disposed.ShouldBeFalse();
        rig.Logged("does not tell how much memory").ShouldBe(1);
    }

    [Fact]
    public void Without_settings_the_defaults_count()
    {
        var (limits, problems) = AcpLimits.Read(null);

        limits.ShouldBe(new AcpLimits(3, 1_500, 4_000, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)));
        problems.ShouldBeEmpty();
    }

    [Fact]
    public void Every_setting_can_be_changed()
    {
        var (limits, problems) = AcpLimits.Read(Json("""{"maxSessions":5,"maxTreeRssMb":6000,"maxTotalRssMb":12000,"idleClose":{"unwatchedMinutes":20,"watchedMinutes":60}}"""));

        limits.ShouldBe(new AcpLimits(5, 6_000, 12_000, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(60)));
        problems.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"maxSessions":0}""", "acp.maxSessions in client.json is 0, but must be a whole number from 1 to 100: 3 counts")]
    [InlineData("""{"maxSessions":"many"}""", "acp.maxSessions in client.json is \"many\"")]
    [InlineData("""{"maxTreeRssMb":1.5}""", "acp.maxTreeRssMb in client.json is 1.5")]
    [InlineData("""{"maxTotalRssMb":-1}""", "acp.maxTotalRssMb in client.json is -1")]
    [InlineData("""{"idleClose":{"unwatchedMinutes":0}}""", "acp.idleClose.unwatchedMinutes in client.json is 0")]
    [InlineData("""{"idleClose":10}""", "acp.idleClose in client.json must be a group of settings")]
    [InlineData("""{"maxSession":2}""", "acp.maxSession in client.json is not a setting")]
    [InlineData("3", "acp in client.json must be a group of settings")]
    public void A_wrong_value_is_named_and_the_default_counts(string acp, string problem)
    {
        var (limits, problems) = AcpLimits.Read(Json(acp));

        limits.ShouldBe(AcpLimits.Default);
        problems.ShouldHaveSingleItem().ShouldStartWith(problem);
    }

    [Fact]
    public void A_wrong_value_in_the_file_does_not_stop_the_client_and_is_logged_once()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("cb1974-").FullName, "client.json");
        File.WriteAllText(file, """{"project":"CB","acp":{"maxSessions":"many","maxTotalRssMb":8000}}""");
        using var config = new ConfigStore(file);
        var log = new ActivityLog(TimeProvider.System);
        var budget = new ConsoleBudget(config, TimeProvider.System, log);

        budget.Limits.ShouldBe(AcpLimits.Default with { MaxTotalMb = 8_000 });
        _ = budget.Limits;
        log.Snapshot().ShouldHaveSingleItem().Message.ShouldContain("acp.maxSessions");

        config.Update(c => c.DeviceName = "pc").Project.ShouldBe("CB");
        File.ReadAllText(file).ShouldContain("\"many\"", Case.Sensitive, "what a person wrote is kept");
    }

    [Fact]
    public async Task The_memory_of_a_real_agent_and_its_child_is_read()
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "fake-agent.dll"), "acp"]) { UseShellExecute = false, RedirectStandardInput = true };
        start.Environment["FAKE_ACP"] = "child";
        using var agent = Process.Start(start)!;
        try
        {
            var tree = new AgentTree(agent.Id);
            await HostHarness.Eventually(() => TreeUse.Read(agent.Id, tree.Running()) is { Processes: >= 2 });

            TreeUse.Read(agent.Id, tree.Running())!.Bytes.ShouldBeGreaterThan(10L * 1024 * 1024, "two .NET processes");
            if (!OperatingSystem.IsWindows())
            {
                // macOS is read through ps; Linux has the same command.
                var use = TreeUse.Sum(TreeUse.Ps().ShouldNotBeNull(), agent.Id).ShouldNotBeNull();
                use.Processes.ShouldBe(2);
                use.Bytes.ShouldBeGreaterThan(10L * 1024 * 1024);
            }
        }
        finally
        {
            agent.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void A_process_table_is_summed_from_the_agent_down()
    {
        const string table = "    1     0  9000\n  100     1  2000\n  101   100  3000\n  102   101   500\n  200     1  7000\nnot a row\n";

        TreeUse.Sum(table, 100).ShouldBe(new TreeUse(5_500 * 1024, 3));
        TreeUse.Sum(table, 999).ShouldBe(new TreeUse(0, 0), "it has ended");
        TreeUse.Sum("", 100).ShouldBeNull();
    }
}
