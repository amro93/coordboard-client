using Coordboard.Client.Server;

namespace Coordboard.Client.Local;

/// <summary>
/// Why an attach was refused when this client does not know the agent. CB-2083 (2026-12-19): right after a client update
/// the new build had not loaded cb-monitor yet, and the refusal read "homed on 'ZEPHYRUS-G16 (CB)' (…), not this device"
/// while naming this very device; a minute later the same attach worked. The home being this device now says so.
/// </summary>
internal static class AttachRefusal
{
    public static string Detail(string handle, string project, AgentHomeInfo info, Guid? thisDeviceId)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!info.Exists)
        {
            return $"Agent '{handle}' does not exist on project {project}.";
        }

        if (info.HomeDeviceId is null || info.HomeDeviceName is null)
        {
            return $"Agent '{handle}' has no home device yet (move its home to this device first).";
        }

        return info.HomeDeviceId == thisDeviceId
            ? $"Agent '{handle}' is homed on this device ('{info.HomeDeviceName}'), but this client has not loaded it yet "
              + "(it just started or is still syncing its agents): retry in a few seconds."
            : $"Agent '{handle}' is homed on '{info.HomeDeviceName}' ({info.HomeDeviceId}), not this device.";
    }
}
