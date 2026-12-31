using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-3244: the run limits of the project on the board (Project settings, General), as the board's agent list has them; null
/// where it says none (an older board). The numbers of client.json are the computer owner's upper bound: the lower one counts.
/// The client writes its built-in values into that file itself, so those two are no choice of the owner and bound nothing.
/// </summary>
public sealed record ProjectLimits(int? ContextTokens = null, int? RunMinutes = null, int? UnreadRepeats = null)
{
    /// <summary>The repeats of the same unread messages after which an agent counts as stuck, when the board names no number.</summary>
    public const int BuiltInRepeats = 3;

    public static readonly ProjectLimits None = new();

    /// <summary>The limits an agent list carries; every agent of it has the same, those of its project.</summary>
    public static ProjectLimits Of(AgentInfo agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return new ProjectLimits(agent.ContextTokenLimit, agent.MaxRunMinutes, agent.UnreadRepeatLimit);
    }

    /// <summary>The context size past which a session is replaced (<see cref="SessionContinuity"/>).</summary>
    public int ContextTokensOn(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Lower(ContextTokens, config.ContextLimitTokens, ClientConfig.BuiltInContextLimitTokens);
    }

    /// <summary>The minutes a run may work.</summary>
    public int RunMinutesOn(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Lower(RunMinutes, config.MaxRunMinutes, ClientConfig.BuiltInMaxRunMinutes);
    }

    /// <summary>The repeat of the same unread messages that is reported as stuck.</summary>
    public int StuckAfter => UnreadRepeats is > 0 and var n ? n : BuiltInRepeats;

    private static int Lower(int? project, int own, int builtIn) =>
        project is not (> 0 and var limit) ? own
        : own <= 0 || own == builtIn ? limit
        : Math.Min(limit, own);
}
