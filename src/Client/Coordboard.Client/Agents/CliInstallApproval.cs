using System.Globalization;
using System.Text.Json;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Server;

namespace Coordboard.Client.Agents;

/// <summary>CB-656: what the PO decided about installing a CLI.</summary>
public sealed record InstallApproval(bool Approved, bool Pending = false, int? Number = null, string? Message = null);

/// <summary>
/// CB-656: installing software needs the PO's approval every time. The client asks on the board with the same approval
/// request a headless run uses (CB-358) and installs only after Approve. The board answers each request after its own
/// approval wait (2 minutes by default); CB-1448: the client asks the same request again until the window ends, so an
/// approval given later in that window is used at once.
/// </summary>
public interface IInstallApproval
{
    Task<InstallApproval> RequestAsync(CliInstallRecipe recipe, CancellationToken ct = default);
}

/// <summary>
/// CB-656: asks the board through its approval request. The console speaks to the board as one of the device's own agents
/// (an approval belongs to a participant, SOP 05); an idle agent is preferred so the request is not tied to a card.
/// </summary>
public sealed class BoardInstallApproval(IServerApi api, IAgentTokenSource tokens, AgentHost host, ConfigStore config) : IInstallApproval
{
    /// <summary>The tool name the board's approval row carries (the CLI, its source and version are in the arguments).</summary>
    public const string ToolName = "install-cli";

    /// <summary>CB-1448: how long one install waits for the PO's decision, asking the same request again as the board's wait ends.</summary>
    public static readonly TimeSpan ApprovalWindow = TimeSpan.FromMinutes(15);

    /// <summary>CB-1448: the least time between two asks, so a board that answers at once is not asked in a tight loop.</summary>
    public static readonly TimeSpan MinAskGap = TimeSpan.FromSeconds(10);

    public async Task<InstallApproval> RequestAsync(CliInstallRecipe recipe, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        var project = config.Current.Project;
        if (string.IsNullOrWhiteSpace(project)) throw new InvalidOperationException("this client is not connected to a project");
        var handle = PickAgent();
        if (handle is null) throw new InvalidOperationException("this client has no agent to ask the board's approval with; add an agent to this client first");
        var args = new
        {
            tool_name = ToolName,
            input = new
            {
                cli = recipe.Cli,
                command = recipe.Command,
                source = recipe.Source,
                version = recipe.Version,
                installer = CliInstallCatalog.InstallerText(recipe),
                // "every time": a fresh stamp makes each install distinct, so no earlier "always"/"card" approval
                // (which the board matches by tool + arguments) can silently auto-approve a later install. The stamp is
                // the same for every ask of this install, so the board waits on the one pending approval (CB-1065).
                requestedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            },
        };
        return await AskUntilDecidedAsync(
            async c =>
            {
                var token = await tokens.GetAsync(handle, Guid.NewGuid(), c).ConfigureAwait(false);
                return await api.CallToolAsync(token, project, "approval_request", args, c).ConfigureAwait(false);
            },
            ApprovalWindow, MinAskGap, () => DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// CB-1448: asks until the PO decides or the window ends. Each answer that is still open ("Asked the PO for approval #n")
    /// is followed by another ask of the same request, so the approval given in a later minute is used. A refusal or an
    /// approval ends it at once.
    /// </summary>
    internal static async Task<InstallApproval> AskUntilDecidedAsync(Func<CancellationToken, Task<string?>> ask, TimeSpan window,
        TimeSpan minGap, Func<DateTimeOffset> now, CancellationToken ct)
    {
        var deadline = now() + window;
        while (true)
        {
            var started = now();
            var answer = Parse(await ask(ct).ConfigureAwait(false));
            if (!answer.Pending || now() >= deadline) return answer;
            var pause = minGap - (now() - started);
            if (pause > TimeSpan.Zero) await Task.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    /// <summary>An agent of this device, an idle one first; null when it has none.</summary>
    private string? PickAgent()
    {
        var agents = host.Agents.OrderBy(a => a.Handle, StringComparer.OrdinalIgnoreCase).ToList();
        return agents.FirstOrDefault(a => host.HeadlessRunNow(a.Handle) is null)?.Handle ?? agents.FirstOrDefault()?.Handle;
    }

    /// <summary>The permission-prompt answer ({"behavior":"allow"|"deny", "message":…}) or plain board text.</summary>
    internal static InstallApproval Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(false, Message: "the board gave no answer");
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("behavior", out var behavior))
            {
                var allow = behavior.ValueKind == JsonValueKind.String
                    && string.Equals(behavior.GetString(), "allow", StringComparison.OrdinalIgnoreCase);
                var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return allow ? new(true, Message: message) : Pending(message);
            }
        }
        catch (JsonException)
        {
            // plain text, handled below
        }

        return text.Contains("approval", StringComparison.OrdinalIgnoreCase) ? Pending(text) : new(false, Message: text);
    }

    private static InstallApproval Pending(string? message)
    {
        var pending = message is not null && message.Contains("Asked the PO for approval", StringComparison.OrdinalIgnoreCase);
        return new(false, Pending: pending, Number: NumberIn(message), Message: message);
    }

    /// <summary>The approval number in "… approval #12 …", or null.</summary>
    internal static int? NumberIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var at = text.IndexOf('#', StringComparison.Ordinal);
        while (at >= 0 && at + 1 < text.Length)
        {
            var end = at + 1;
            while (end < text.Length && char.IsDigit(text[end])) end++;
            if (end > at + 1 && int.TryParse(text.AsSpan(at + 1, end - at - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            {
                return n;
            }

            at = text.IndexOf('#', at + 1);
        }

        return null;
    }
}