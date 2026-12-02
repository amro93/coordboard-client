using System.Collections.Concurrent;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-493 (sop-v2/03 §3, 13 C17, CB-342): per-process supervisor identity and drain state.
/// Local drain pauses claiming across every enrolled project; per-project drain from a board
/// pauses claiming only for that project.
/// </summary>
public sealed class SupervisorState
{
    private readonly ConcurrentDictionary<string, bool> _projectDraining = new(StringComparer.OrdinalIgnoreCase);

    public Guid InstanceId { get; } = Guid.NewGuid();

    public bool LocalDraining { get; set; }

    public void SetProjectDraining(string project, bool draining) => _projectDraining[project] = draining;

    public bool IsDraining(string? project = null) =>
        LocalDraining || (project is not null && _projectDraining.TryGetValue(project, out var d) && d);
}
