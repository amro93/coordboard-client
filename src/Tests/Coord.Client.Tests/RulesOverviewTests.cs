using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;
using Coordboard.Client.Update;

namespace Coord.Client.Tests;

/// <summary>
/// CB-2919: a client with another list stops no agent that can work; who waits for the yes, who can't work and what gets round
/// the folder limit is named; and the yes replaces the older, wider rules.
/// </summary>
public sealed class RulesOverviewTests : IDisposable
{
    /// <summary>What the client offered until now (8021ac82) wrote into every agent's folder, without asking.</summary>
    private static readonly string[] OldList =
    [
        "mcp__coordboard", "Read", "Edit", "Write", "Glob", "Grep", "Bash(git:*)", "Bash(mkdir:*)", "Bash(ls:*)",
        "PowerShell(git:*)", "PowerShell(mkdir:*)", "PowerShell(New-Item:*)", "PowerShell(Get-ChildItem:*)",
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("cb2919").FullName;
    private readonly ConfigStore _store;

    public RulesOverviewTests()
    {
        Directory.CreateDirectory(Home);
        _store = new ConfigStore(Path.Combine(_root, "client.json"));
        _store.Update(c => (c.Server, c.Project) = ("https://board.test", "ONE"));
    }

    private string Home => Path.Combine(_root, "home");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void After_an_update_an_agent_with_old_rules_goes_on_and_is_named_as_waiting()
    {
        Agent("old", OldList);
        Agent("bare", null);

        var all = Read();

        all.Select(a => a.Handle).ShouldBe(["bare", "old"]);
        var old = all.Single(a => a.Handle == "old");
        (old.CanWork, old.WaitsForYes, old.Why, old.Wider).ShouldBe((true, true, null, null));
        var bare = all.Single(a => a.Handle == "bare");
        (bare.CanWork, bare.WaitsForYes).ShouldBe((false, true));
        bare.Why.ShouldBe(WorkRules.WaitsReason);
        bare.Why!.ShouldContain("coordboard-client headless-rules approve");
        RulesOverview.Summary(all).ShouldBe("1 of 2 Claude agent(s) go on working; 1 of them with old rules, waiting for your yes (old); 1 can't work (bare); "
            + "to say yes, run `coordboard-client headless-rules approve` in a terminal on this computer");
    }

    [Fact]
    public async Task The_yes_replaces_the_old_rules_keeps_a_copy_and_nobody_waits()
    {
        var folder = Agent("old", OldList);
        var before = File.ReadAllText(Settings(folder));

        var said = await Approve();

        var (allow, deny) = Rules(folder);
        allow.ShouldNotContain("Edit");
        allow.ShouldNotContain("Write");
        allow.ShouldNotContain("Bash(git:*)");
        allow.ShouldNotContain("PowerShell(New-Item:*)");
        allow.ShouldContain("Edit(/**)");
        HeadlessPermissions.Permits(allow, deny, "Bash", "git push origin main").ShouldBeFalse();
        var copy = Directory.GetFiles(Path.Combine(folder, ".claude"), "settings.local.json.before-*").ShouldHaveSingleItem();
        File.ReadAllText(copy).ShouldBe(before);
        said.ShouldContain(copy);
        var now = Read().ShouldHaveSingleItem();
        (now.CanWork, now.WaitsForYes, now.Wider).ShouldBe((true, false, null));

        await Approve(); // nothing leaves the file now, so there is nothing to keep
        Directory.GetFiles(Path.Combine(folder, ".claude"), "settings.local.json.before-*").Length.ShouldBe(1);
    }

    [Fact]
    public async Task The_list_says_before_the_yes_what_it_changes_and_what_the_rules_cannot_do()
    {
        Agent("old", OldList);
        var output = new StringWriter();

        (await HeadlessRulesCommand.ExecuteAsync(["approve"], _store, output, TextWriter.Null, inputRedirected: false, new StringReader("no\n"), Home)).ShouldBe(1);

        var said = output.ToString();
        var question = said.IndexOf("Type yes", StringComparison.Ordinal);
        foreach (var limit in WorkRules.Limits) said.IndexOf(limit, StringComparison.Ordinal).ShouldBeInRange(0, question);
        said.IndexOf("only in its work folder", StringComparison.Ordinal).ShouldBeInRange(0, question);
        said.ShouldContain("works with old rules, waits for your yes");
    }

    [Theory]
    [InlineData("user", "the rule Edit in the user's Claude settings.json")]
    [InlineData("project", "the rule Edit in .claude/settings.json")]
    [InlineData("main checkout", "the rule Edit in the main checkout's .claude/settings.local.json")]
    public async Task A_general_rule_outside_the_agents_own_file_is_named_and_not_changed(string where, string wider)
    {
        var folder = Agent("a", OldList);
        var main = Path.Combine(_root, "main");
        var file = where switch
        {
            "user" => Path.Combine(Home, "settings.json"),
            "project" => Path.Combine(folder, ".claude", "settings.json"),
            _ => Settings(main),
        };
        if (where == "main checkout")
        {
            var gitDir = Path.Combine(main, ".git", "worktrees", "a");
            Directory.CreateDirectory(gitDir);
            File.WriteAllText(Path.Combine(gitDir, "commondir"), "../..\n");
            File.WriteAllText(Path.Combine(folder, ".git"), $"gitdir: {gitDir}\n");
        }

        Put(file, ["Edit"]);
        var before = File.ReadAllText(file);

        var said = await Approve();

        File.ReadAllText(file).ShouldBe(before);
        Read().Single().Wider.ShouldBe(wider);
        said.ShouldContain(wider);
    }

    [Theory]
    [InlineData("Edit(*)", false)] // tried with Claude Code 2.1.357: these stay in the folder
    [InlineData("Edit(**)", false)]
    [InlineData("Edit(/**)", false)]
    [InlineData("Edit(//tmp/notes/**)", false)] // one more folder, given on purpose
    [InlineData("Write", true)]
    [InlineData("Edit(//**)", true)]
    [InlineData("Bash(git status*)", false)]
    public void Only_a_rule_that_reaches_everything_gets_round_the_limit(string rule, bool wider)
    {
        Agent("a", OldList);
        Put(Path.Combine(Home, "settings.json"), [rule]);
        (Read().Single().Wider is not null).ShouldBe(wider);
    }

    [Theory]
    [InlineData(@"Edit(C:/**)", true)]
    [InlineData(@"Edit(c:/**)", true)]
    [InlineData(@"Edit(C:\**)", true)]
    [InlineData(@"Edit(C:\Users\**)", true)]
    [InlineData(@"Edit(c:/users/**)", true)]
    [InlineData(@"Edit(//c/**)", true)]
    [InlineData(@"Edit(//c/Users/**)", true)]
    [InlineData(@"Edit(D:/**)", true)] // a whole drive, though not this one
    [InlineData(@"Edit(//d/**)", true)]
    [InlineData(@"Edit(D:/notes/**)", false)] // one more folder, given on purpose
    [InlineData(@"Edit(C:\notes\**)", false)]
    [InlineData(@"Edit(C:/Users/me/work/**)", false)] // the work folder itself
    [InlineData(@"Edit(C:/Users/me/work/src/**)", false)]
    public void A_rule_with_a_drive_is_read_as_Claude_Code_reads_it_on_Windows(string rule, bool wider) =>
        ClaudeWorkCheck.ReachesOut(rule, @"C:\Users\me\work").ShouldBe(wider);

    [Theory]
    [InlineData(@"Edit(C:/**)")]
    [InlineData(@"Edit(d:\**)")]
    public async Task A_rule_with_a_drive_is_named_wherever_it_stands(string rule)
    {
        var folder = Agent("a", OldList);
        await Approve();

        foreach (var (file, name) in new[]
        {
            (Path.Combine(Home, "settings.json"), "the user's Claude settings.json"),
            (Path.Combine(folder, ".claude", "settings.json"), ".claude/settings.json"),
        })
        {
            Put(file, [rule]);
            Read().Single().Wider.ShouldBe($"the rule {rule} in {name}");
            File.Delete(file);
        }

        ClaudeWorkCheck.WiderThanFolder(folder, Home, ["--allowedTools", rule], null, approved: true).ShouldBe($"the rule {rule} in its start options");
        Read().Single().Wider.ShouldBeNull();

        Put(Settings(folder), [.. McpConfigWriter.ClaudeAllowedTools, rule]);
        Read().Single().Wider.ShouldBe($"the rule {rule} in .claude/settings.local.json");
    }

    [Fact]
    public void A_rule_for_a_folder_on_another_drive_alone_does_not_let_the_agent_work()
    {
        Agent("a", ["Bash(git commit:*)", "Edit(D:/notes/**)"]);
        Read().Single().CanWork.ShouldBeFalse("its own work folder is not in the rule");
    }

    [Theory]
    [InlineData("Edit(//**)")]
    [InlineData("Edit(~/**)")]
    public async Task A_wide_path_rule_in_the_agents_own_file_stays_and_is_named(string rule)
    {
        // "~" is this account's home, so that agent works in a folder below it.
        var folder = rule.Contains('~', StringComparison.Ordinal)
            ? Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cb2919-test-" + Guid.NewGuid().ToString("N"))).FullName
            : Folder("a");
        try
        {
            Put(Settings(folder), [.. OldList, rule]);
            _store.Update(c => c.Agents["a"] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" });

            var said = await Approve();

            Rules(folder).Allow.ShouldContain(rule, "somebody wrote it on purpose");
            Read().Single().Wider.ShouldBe($"the rule {rule} in .claude/settings.local.json");
            said.ShouldContain($"the rule {rule} in .claude/settings.local.json");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_general_rule_written_into_the_agents_own_file_after_the_yes_is_named()
    {
        var folder = Agent("a", OldList);
        await Approve();
        Read().Single().Wider.ShouldBeNull();

        Put(Settings(folder), [.. McpConfigWriter.ClaudeAllowedTools, "Edit"]);

        Read().Single().Wider.ShouldBe("the rule Edit in .claude/settings.local.json");
    }

    [Theory]
    [InlineData("Edit", false)]
    [InlineData("Write", false)]
    [InlineData("MultiEdit", true)]
    [InlineData("NotebookEdit", true)]
    [InlineData("PowerShell(New-Item:*)", true)]
    [InlineData("Bash(git:*)", false)] // git commit stays refused
    [InlineData("PowerShell(git:*)", true)]
    [InlineData("Bash(git rebase*)", true)]
    [InlineData("Bash(git fetch*)", true)]
    [InlineData("Bash(git merge*)", true)]
    [InlineData("PowerShell(git merge*)", true)]
    public async Task A_persons_own_prohibition_stays_after_the_yes_and_after_linking(string rule, bool canWork)
    {
        var folder = Agent("a", null);
        Directory.CreateDirectory(Path.GetDirectoryName(Settings(folder))!);
        File.WriteAllText(Settings(folder), JsonSerializer.Serialize(new { permissions = new { allow = OldList, deny = new[] { rule } } }));

        await Approve();
        Rules(folder).Deny.ShouldContain(rule);
        Read().Single().CanWork.ShouldBe(canWork);

        AgentLink.Link("claude", "a", folder, "/opt/coordboard-client", null,
            headlessRules: HeadlessPermissions.RulesIfApproved(_store.Current), replacedRules: WorkRules.WrittenBefore(_store.Current));
        Rules(folder).Deny.ShouldContain(rule);
        Read().Single().CanWork.ShouldBe(canWork);
    }

    [Fact]
    public async Task Only_the_prohibitions_an_older_client_wrote_itself_are_replaced()
    {
        var folder = Agent("a", null);
        Directory.CreateDirectory(Path.GetDirectoryName(Settings(folder))!);
        // What the older builds of CB-2304 wrote as a deny and a later one replaced (looked up in this file's history).
        string[] ours = [.. new[] { "git push*:*", "git rebase*--exec*", "git fetch*--upload-pack*", "git diff*--ext-diff*" }.SelectMany(c => new[] { $"Bash({c})", $"PowerShell({c})" })];
        File.WriteAllText(Settings(folder), JsonSerializer.Serialize(new { permissions = new { allow = OldList, deny = ours.Append("Bash(make clean)") } }));

        await Approve();

        Rules(folder).Deny.ShouldBe(["Bash(make clean)", .. HeadlessPermissions.AllDenies().Distinct()], ignoreOrder: true);
    }

    [Fact]
    public void A_mode_that_asks_nobody_is_named()
    {
        Agent("a", OldList);
        File.WriteAllText(Path.Combine(Home, "settings.json"), """{"permissions":{"defaultMode":"bypassPermissions"}}""");
        Read().Single().Wider.ShouldBeNull("CB-3615: the client says the mode itself, so the file changes nothing");
        RulesOverview.Of(_store.Current, "a", _store.Current.Agents["a"], Home, bypass: true)!.Wider!.ShouldContain("bypassPermissions");
    }

    [Fact]
    public async Task The_yes_counts_for_the_agents_of_every_project_here()
    {
        Agent("first", OldList);
        var folder = Folder("second");
        Put(Settings(folder), OldList);
        _store.Update(c => c.Projects.Add(new EnrolmentConfig
        {
            Server = "https://board.test", Project = "TWO", Agents = { ["second"] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" } },
        }));
        Read().Select(a => a.Handle).ShouldBe(["first", "second"]);

        await Approve();

        Rules(folder).Allow.ShouldNotContain("Edit");
        Read().ShouldAllBe(a => !a.WaitsForYes);
    }

    [Fact]
    public async Task One_folder_that_cannot_be_written_does_not_keep_the_others_on_old_rules()
    {
        File.WriteAllText(Settings(Agent("broken", OldList)), "{ not json");
        var good = Agent("good", OldList);
        var error = new StringWriter();

        (await HeadlessRulesCommand.ExecuteAsync(["approve"], _store, TextWriter.Null, error, inputRedirected: false, new StringReader("yes\n"), Home)).ShouldBe(1);

        error.ToString().ShouldContain("broken");
        Rules(good).Allow.ShouldNotContain("Edit");
    }

    // ---- the three gaps from the review of CB-2493 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_board_yes_for_another_list_does_not_keep_its_commands_when_somebody_says_yes_in_the_terminal(bool stands)
    {
        var folder = Agent("a", [.. OldList, "Bash(npm audit fix)"]);
        _store.Update(c =>
        {
            c.WorkRulesCommands = ["npm audit fix"];
            c.WorkRulesWritten = ["npm audit fix"];
            c.WorkRulesFingerprint = stands ? WorkRules.Fingerprint(c.WorkRulesCommands) : "the-list-of-an-older-client";
        });

        await Approve();

        Rules(folder).Allow.Contains("Bash(npm audit fix)").ShouldBe(stands);
        WorkRules.ApprovedFingerprint(_store.Current).ShouldBe(WorkRules.Fingerprint(stands ? ["npm audit fix"] : []));
    }

    [Theory]
    [InlineData("link")]
    [InlineData("setup")]
    public void Linking_an_agent_to_a_folder_it_had_before_removes_older_project_commands(string by)
    {
        var folder = Agent("a", ["Bash(npm audit fix)", "Bash(make all)"]);
        var cfg = new ClientConfig { WorkRulesCommands = ["npm ci"], WorkRulesWritten = ["npm audit fix", "npm ci"] };
        cfg.WorkRulesFingerprint = WorkRules.Fingerprint(cfg.WorkRulesCommands);

        var rules = HeadlessPermissions.RulesIfApproved(cfg);
        if (by == "link") AgentLink.Link("claude", "a", folder, "/opt/coordboard-client", null, headlessRules: rules, replacedRules: WorkRules.WrittenBefore(cfg));
        else McpConfigWriter.Write(AgentApps.Find("claude-code")!, folder, "http://127.0.0.1:7789/mcp", true, "a", rules, WorkRules.WrittenBefore(cfg));

        var allow = Rules(folder).Allow;
        allow.ShouldNotContain("Bash(npm audit fix)");
        allow.ShouldContain("Bash(npm ci)");
        allow.ShouldContain("Bash(make all)", "a person's own rule stays");
    }

    [Theory]
    [InlineData("https://board.test", "TWO", true)]
    [InlineData("https://other.test", "ONE", true)]
    [InlineData("https://board.test/", "one", false)]
    public void Another_first_project_starts_without_the_yes_of_the_old_one(string server, string project, bool gone)
    {
        _store.Update(c =>
        {
            c.WorkRulesCommands = ["npm ci"];
            c.WorkRulesWritten = ["npm ci"];
            c.WorkRulesFingerprint = WorkRules.Fingerprint(c.WorkRulesCommands);
        });

        _store.Update(c => (c.Server, c.Project) = (server, project));

        (WorkRules.IfApproved(_store.Current) is null).ShouldBe(gone);
        _store.Current.WorkRulesCommands.Count.ShouldBe(gone ? 0 : 1);
        _store.Current.WorkRulesWritten.ShouldBe(["npm ci"], "the next yes still finds them in the folders");
    }

    [Fact]
    public void Another_first_project_starts_without_the_yes_also_when_the_old_one_had_no_commands()
    {
        _store.Update(c => c.WorkRulesFingerprint = WorkRules.Fingerprint([]));
        WorkRules.IfApproved(_store.Current).ShouldNotBeNull();

        _store.Update(c => c.Project = "TWO");

        WorkRules.IfApproved(_store.Current).ShouldBeNull();
    }

    // ---- the refused git options ----

    [Theory]
    [InlineData("git diff --output=../x.patch", false)]
    [InlineData("git diff HEAD~1 --output ../x.patch", false)]
    [InlineData("git log -p --output=/tmp/x", false)]
    [InlineData("git show HEAD --output=/tmp/x", false)]
    [InlineData("git diff --stat", true)]
    [InlineData("git log --oneline -5", true)]
    public void An_option_that_writes_a_file_is_refused(string command, bool allowed)
    {
        foreach (var shell in new[] { "Bash", "PowerShell" })
            HeadlessPermissions.Permits(McpConfigWriter.ClaudeAllowedTools, HeadlessPermissions.AllDenies(), shell, command).ShouldBe(allowed, shell);
    }

    [Fact]
    public void The_list_shows_the_folder_limit_in_words() =>
        WorkRules.Groups([]).Single(g => g.Key == "files").Commands.ShouldContain("Edit and Write, only in the agent's work folder");

    // ---- where it is said ----

    [Fact]
    public async Task The_report_carries_the_notice_until_the_yes()
    {
        var folder = Agent("claude-web-1", OldList);
        using var h = new HostHarness(c => c.Agents["claude-web-1"] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" }, claudeHome: Home);
        h.AddAgent("claude-web-1", app: "claude-code");
        var builder = new AgentReportBuilder(h.Host, h.Config, new GitWorkspaceProbe(), h.Clock, _ => null, _root);
        var before = builder.StatusSignature();
        var report = builder.BuildClient().Agents.Single();
        report.CanWork.ShouldBe(true);
        report.RulesNotice.ShouldBe(new RulesNotice(true));

        (await HeadlessRulesCommand.ExecuteAsync(["approve"], h.Config, TextWriter.Null, TextWriter.Null, inputRedirected: false, new StringReader("yes\n"), Home)).ShouldBe(0);

        builder.BuildClient().Agents.Single().RulesNotice.ShouldBeNull();
        builder.StatusSignature().ShouldNotBe(before, "the next pulse tells the board");
    }

    [Fact]
    public async Task An_update_reports_who_goes_on_and_who_waits()
    {
        Agent("old", OldList);
        _store.Update(c => c.DeviceId = Guid.NewGuid());
        var pointer = Path.Combine(_root, "client-build.json");
        ClientBuilds.Write(pointer, new ClientBuildPointer(_root, null, new ClientUpdateOutcome("10.0.0+aaaaaaa", "10.0.0+bbbbbbb", ClientUpdateOutcomes.Updated, null, DateTimeOffset.UtcNow)));
        var api = new FakeServerApi();

        (await ClientUpdateReporter.ReportOnceAsync(pointer, api, new FakeDeviceTokens(), _store, null, CancellationToken.None)).ShouldBeTrue();

        var result = api.ClientActions.ShouldHaveSingleItem().Action.Result;
        result.ShouldStartWith("updated from 10.0.0+aaaaaaa to 10.0.0+bbbbbbb; 1 of 1 Claude agent(s) go on working");
        result.ShouldContain("waiting for your yes (old)");
        result.Length.ShouldBeLessThanOrEqualTo(500);
    }

    [Fact]
    public void Status_says_who_waits_and_what_to_type()
    {
        const string runs = "[]";
        var waits = StatusCommand.Format("a", """{"handle":"a","mode":"client-run","status":"idle","canWork":true,"rulesNotice":{"waitsForYes":true,"wider":"the rule Edit in x"}}""", runs);
        waits.ShouldContain("works with old rules, waits for your yes: run `coordboard-client headless-rules approve`");
        waits.ShouldContain("may change files outside its work folder: the rule Edit in x");

        var stopped = StatusCommand.Format("a", JsonSerializer.Serialize(new { handle = "a", mode = "client-run", status = "idle", canWork = false, cannotWorkReason = WorkRules.WaitsReason, rulesNotice = new { waitsForYes = true } }), runs);
        stopped.ShouldContain("gets no work: waits for the yes to its command list: run `coordboard-client headless-rules approve`");
        stopped.ShouldNotContain("works with old rules");

        StatusCommand.Format("a", """{"handle":"a","mode":"client-run","status":"idle","canWork":true}""", runs).ShouldNotContain("rules");
    }

    private IReadOnlyList<AgentRules> Read() => RulesOverview.Read(_store.Current, Home);

    private async Task<string> Approve()
    {
        var output = new StringWriter();
        (await HeadlessRulesCommand.ExecuteAsync(["approve"], _store, output, TextWriter.Null, inputRedirected: false, new StringReader("yes\n"), Home)).ShouldBe(0);
        return output.ToString();
    }

    private string Folder(string handle) => Directory.CreateDirectory(Path.Combine(_root, "work", handle)).FullName;

    private string Agent(string handle, string[]? allow)
    {
        var folder = Folder(handle);
        if (allow is not null) Put(Settings(folder), allow);
        _store.Update(c => c.Agents[handle] = new AgentLocalConfig { WorkDir = folder, App = "claude-code" });
        return folder;
    }

    private static string Settings(string folder) => Path.Combine(folder, ".claude", "settings.local.json");

    private static void Put(string path, string[] allow)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new { permissions = new { allow } }));
    }

    private static (List<string> Allow, List<string> Deny) Rules(string folder)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Settings(folder)));
        List<string> Of(string name) => doc.RootElement.GetProperty("permissions").TryGetProperty(name, out var l) ? [.. l.EnumerateArray().Select(x => x.GetString()!)] : [];
        return (Of("allow"), Of("deny"));
    }
}
