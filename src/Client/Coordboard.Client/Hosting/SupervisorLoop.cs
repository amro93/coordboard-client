using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-494 (sop-v2/04 §3, CB-342): the machine's supervisor loop. Every <see cref="PollInterval"/> (with jitter) it wakes the
/// idle supervised agents of every project this client serves, so each one claims its next card as a supervised claim, while
/// the machine is under <c>maxConcurrentTasks</c> and the app's run slots (one gate for every project, <see cref="MachineSlots"/>).
/// Projects take turns: one agent of each project per round, and the first project of a pass rotates, so a busy project never
/// starves another; inside a project the agent after the one woken last goes first. A drained project (local or board drain, CB-493) is skipped.
/// <para>
/// The first pass is the crash recovery: a card this supervisor still holds at <c>running</c> with no run going (the client
/// was killed) is continued by the agent's wake (<see cref="SupervisedDriver.IsInterrupted"/>); one whose lease ran out was
/// reaped by the board and is claimed again with the next fence. Pushes ("work ready", a message) still wake an agent at once
/// through the push stream; the poll is the floor. Each agent runs one card at a time, so a card has one driver.
/// </para>
/// </summary>
public sealed class SupervisorLoop(
    AgentHost firstProject, Enrolments others, MachineSlots slots, SupervisorState supervisor, ConfigStore config,
    TimeProvider clock, ActivityLog log) : BackgroundService
{
    /// <summary>How often the supervisor looks for work when nothing pushed it (sop-v2/04: 15 s, plus up to half again of jitter).</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    /// <summary>CB-3129: how long a pass waits for one agent's wake before it goes on with the next agent.</summary>
    public static readonly TimeSpan WakeWait = TimeSpan.FromMinutes(1);

    /// <summary>CB-513: test-only, the chaos suite's shorter poll (seconds instead of 15 s). Never set in production.</summary>
    internal static TimeSpan? PollIntervalForTests { get; set; }

    private int _turn;
    private readonly Dictionary<AgentHost, string> _lastWoken = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested) // CB-3069: a call that got no answer is "cancelled" too
            {
                log.Write(LogKinds.Error, null, $"supervisor pass failed: {e.Message}");
            }

            try
            {
                await Task.Delay(Jitter(PollIntervalForTests ?? PollInterval), clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass: wakes idle supervised agents, one per project in turn, while the machine has room. Returns how many it woke.</summary>
    public async Task<int> PassAsync(CancellationToken ct = default)
    {
        var projects = Projects();
        if (projects.Count == 0) return 0;

        // Rotate which project goes first, so the order of client.json never favours one project.
        var start = _turn++ % projects.Count;
        var order = projects.Skip(start).Concat(projects.Take(start))
            .Select(p => (p.Host, Idle: new Queue<string>(AfterLastWoken(p.Host, p.Host.IdleSupervised()))))
            .ToList();
        var woken = 0;
        while (order.Any(p => p.Idle.Count > 0))
        {
            foreach (var (host, idle) in order)
            {
                if (idle.Count == 0) continue;
                if (!slots.HasRoom()) return woken;
                var handle = idle.Dequeue();
                _lastWoken[host] = handle;
                var wake = host.WakeAsync(handle, "supervisor: looking for work", ct);
                woken++;
                if (!await EndsSoonAsync(wake, ct).ConfigureAwait(false)) continue;
                var result = await wake.ConfigureAwait(false);
                if (result.Outcome == WakeOutcome.SlotsBusy) return woken; // no slot for this app: the next pass tries again
            }
        }

        return woken;
    }

    /// <summary>
    /// CB-3129: false when the wake still goes on after <see cref="WakeWait"/>. A wake that checks a finished card again runs
    /// the card's build and tests; it ends by itself, and the other agents don't wait for it.
    /// </summary>
    private async Task<bool> EndsSoonAsync(Task wake, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ended = await Task.WhenAny(wake, Task.Delay(WakeWait, clock, stop.Token)).ConfigureAwait(false) == wake;
        await stop.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ended;
    }

    /// <summary>A project's idle agents, starting after the one woken last, so one busy agent never starves the others.</summary>
    private IEnumerable<string> AfterLastWoken(AgentHost host, IReadOnlyList<string> idle)
    {
        if (!_lastWoken.TryGetValue(host, out var last)) return idle;
        var after = idle.Count(h => string.CompareOrdinal(h, last) <= 0);
        return idle.Skip(after).Concat(idle.Take(after));
    }

    private List<(string Project, AgentHost Host)> Projects()
    {
        var list = new List<(string Project, AgentHost Host)>();
        if (config.Current.Project is { } first && !supervisor.IsDraining(first)) list.Add((first, firstProject));
        foreach (var e in others.All)
        {
            if (supervisor.IsDraining(e.Project)) continue;
            if (e.Services.GetService(typeof(AgentHost)) is AgentHost host) list.Add((e.Project, host));
        }

        return list;
    }

    private static TimeSpan Jitter(TimeSpan b) => b + TimeSpan.FromMilliseconds(Random.Shared.Next(0, (int)(b.TotalMilliseconds / 2)));
}
