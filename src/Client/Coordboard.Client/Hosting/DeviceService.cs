using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Connection;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Coordboard.Client.Setup;

namespace Coordboard.Client.Hosting;

public static class DeviceStatuses
{
    public const string NotConfigured = "not configured";
    public const string SignedOut = "signed out";
    public const string NotEnrolled = "not enrolled";
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Revoked = "revoked";
    public const string Rejected = "rejected";
    public const string Unreachable = "unreachable";

    /// <summary>CB-336: the board refused the status check or errored; retried on the next tick, the push stream kept.</summary>
    public const string Error = "error";
}

/// <summary>CB-4428: whether one project's board took this computer off, and when not, why.</summary>
public sealed record BoardSignOut(string Project, bool Done, string? Why);

/// <summary>Device enrolment (§2), status, and key rotation (§4).</summary>
public sealed class DeviceService(
    IServerApi api,
    ConfigStore config,
    SignInService signIn,
    DeviceKeys keys,
    IDeviceTokenSource deviceTokens,
    TimeProvider clock,
    ActivityLog log)
{
    public string Status { get; private set; } = DeviceStatuses.NotConfigured;

    public string? LastError { get; private set; }

    public DateTimeOffset? LastSeenAt { get; private set; }

    /// <summary>Makes the key pair (private key → credential store) and enrols this device with the signed-in person's token.</summary>
    public async Task<EnrollResponse> EnrollAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (!cfg.IsConfigured)
        {
            throw new InvalidOperationException("Choose a server and project first.");
        }

        if (Setup.ProjectKey.Problem(cfg.Project) is { } keyProblem)
        {
            throw new InvalidOperationException(keyProblem);
        }

        var userToken = await signIn.GetAccessTokenAsync(ct);
        var keyName = CredentialKeys.DeviceKey(cfg.ServerUri!, cfg.Project!);
        using var key = await keys.LoadAsync(keyName, ct) ?? DeviceKeys.Generate();
        await keys.SaveAsync(keyName, key, ct);
        var name = string.IsNullOrWhiteSpace(cfg.DeviceName) ? Environment.MachineName : cfg.DeviceName;
        var result = await api.EnrollDeviceAsync(userToken, cfg.Project!, new EnrollRequest(name, DeviceKeys.PublicKeySpki(key)), ct);
        config.Update(c =>
        {
            c.DeviceId = result.DeviceId;
            c.DeviceName = name;
            c.Fingerprint = result.Fingerprint;
        });
        deviceTokens.Invalidate();
        LastError = null;
        Status = result.Status == "approved" ? DeviceStatuses.Approved : DeviceStatuses.Pending;
        log.Write(LogKinds.Info, null, $"device enrolled as \"{name}\" ({result.Status}), fingerprint {result.Fingerprint}");
        return result;
    }

    /// <summary>
    /// CB-336: asks the board for this device's status. Only the board's explicit answer is a status: 401 means the
    /// device token is refreshed once and, when it is still refused, the person asks (that answer names pending,
    /// rejected or revoked); 400/403/5xx are errors the next tick retries and never stop the push stream.
    /// </summary>
    public async Task<string> RefreshStatusAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (!cfg.IsConfigured)
        {
            return Known(DeviceStatuses.NotConfigured);
        }

        if (cfg.DeviceId is not { } deviceId)
        {
            return Known(await signIn.IsSignedInAsync(ct) ? DeviceStatuses.NotEnrolled : DeviceStatuses.SignedOut);
        }

        using (var key = await keys.LoadAsync(CredentialKeys.DeviceKey(cfg.ServerUri!, cfg.Project!), ct))
        {
            if (key is null)
            {
                var oldDevice = string.IsNullOrWhiteSpace(cfg.DeviceName)
                    ? deviceId.ToString()
                    : $"{cfg.DeviceName} ({deviceId})";
                await ForgetAsync(ct);
                log.Write(LogKinds.Info, null, $"not enrolled: sign in to enrol this device (stale device {oldDevice} has no key in the credential store; an admin can remove it on the board)");
                return Known(DeviceStatuses.NotEnrolled);
            }
        }

        try
        {
            return Read(await StatusOfAsync(cfg.Project!, deviceId, ct));
        }
        catch (NotSignedInException e)
        {
            // The device token was refused and nobody is signed in to say why: sign in or enrol again (we cannot tell
            // pending from revoked, so it is not 'pending').
            return Fail(DeviceStatuses.Error, $"{e.Message} The device token was refused: sign in and enrol this device again.");
        }
        catch (ServerApiException e)
        {
            // A refusal (400/403) or a server error is not proof that the device is pending: retry on the next tick.
            return Fail(DeviceStatuses.Error, e.Message);
        }
        catch (InvalidOperationException e)
        {
            // E.g. the device key is missing from the credential store: enrol again.
            return Fail(DeviceStatuses.Error, e.Message);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Fail(DeviceStatuses.Unreachable, e.Message);
        }
    }

    private async Task<DeviceInfo> StatusOfAsync(string project, Guid deviceId, CancellationToken ct)
    {
        try
        {
            return await AsDeviceAsync(project, deviceId, ct);
        }
        catch (ServerApiException e) when (e.IsUnauthorized)
        {
            // CB-1958: the connection already sent the call once more with a fresh device token; a 401 that is still here
            // means the device is pending, rejected or revoked: only the person's read says which.
            return await AsPersonAsync(project, deviceId, ct);
        }
    }

    private async Task<DeviceInfo> AsDeviceAsync(string project, Guid deviceId, CancellationToken ct) =>
        await api.GetDeviceAsync(BoardBearer.Device, project, deviceId, ct);

    private async Task<DeviceInfo> AsPersonAsync(string project, Guid deviceId, CancellationToken ct) =>
        await api.GetDeviceAsync(await signIn.GetAccessTokenAsync(ct), project, deviceId, ct);

    private string Read(DeviceInfo info)
    {
        LastSeenAt = info.LastSeenAt;
        LastError = null;
        return Status = info.Status;
    }

    private string Known(string status)
    {
        LastError = null;
        return Status = status;
    }

    private string Fail(string status, string message)
    {
        LastError = message;
        return Status = status;
    }

    /// <summary>New key, signed by the new key and sent with the old key's device token; no re-approval (SOP 04).</summary>
    public async Task<string> RotateAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        var deviceId = cfg.DeviceId ?? throw new InvalidOperationException("This device is not enrolled.");
        var keyName = CredentialKeys.DeviceKey(cfg.ServerUri!, cfg.Project!);
        using var newKey = DeviceKeys.Generate();
        var proof = Jws.RotationProof(newKey, deviceId, clock.GetUtcNow());
        var fingerprint = await api.RotateKeyAsync(BoardBearer.Device, deviceId, DeviceKeys.PublicKeySpki(newKey), proof, ct);
        await keys.SaveAsync(keyName, newKey, ct);
        config.Update(c => c.Fingerprint = fingerprint);
        deviceTokens.Invalidate();
        log.Write(LogKinds.Info, null, $"device key rotated, new fingerprint {fingerprint}");
        return fingerprint;
    }

    /// <summary>Forgets the enrolment locally (server/project change): deletes the device key from the credential store.</summary>
    public async Task ForgetAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg.ServerUri is { } server && cfg.Project is { } project)
        {
            await keys.DeleteAsync(CredentialKeys.DeviceKey(server, project), ct);
        }

        config.Update(c =>
        {
            c.DeviceId = null;
            c.Fingerprint = null;
        });
        deviceTokens.Invalidate();
        Status = DeviceStatuses.NotEnrolled;
    }

    /// <summary>
    /// CB-4428: takes this computer off the board, before the client is removed from it: the board revokes the device, and its
    /// keys and its agents' sessions stop working. Asked with the signed-in person's own right; the device has none of its own
    /// for it. Null: this project has no computer on the board. Never throws for a board that refuses or can't be reached: Why
    /// says it, and the person does it on the board.
    /// </summary>
    public async Task<BoardSignOut?> SignOutOfBoardAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (cfg is not { DeviceId: { } deviceId, Project: { Length: > 0 } project } || cfg.ServerUri is null)
        {
            return null;
        }

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(BoardSignOutWait);
        string why;
        try
        {
            await api.RevokeDeviceAsync(await signIn.GetAccessTokenAsync(patience.Token), project, deviceId, patience.Token);
            log.Write(LogKinds.Info, null, "this computer was taken off the board: coordboard is being removed from it");
            return new BoardSignOut(project, true, null);
        }
        catch (NotSignedInException)
        {
            why = "nobody is signed in on this computer any more";
        }
        catch (ServerApiException e)
        {
            why = e.Status is 403 ? "the person who signed in here may not remove computers from this project" : $"the board refused it: {e.Words}";
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            why = "the board can't be reached";
        }

        log.Write(LogKinds.Error, null, $"this computer was not taken off the board: {why}");
        return new BoardSignOut(project, false, why);
    }

    private static readonly TimeSpan BoardSignOutWait = TimeSpan.FromSeconds(30);

    /// <summary>Where a project admin approves this device (server board UI).</summary>
    public string? ApprovalUrl()
    {
        var cfg = config.Current;
        return cfg.ServerUri is { } s && cfg.Project is { } p && cfg.DeviceId is { } d
            ? $"{s.GetLeftPart(UriPartial.Authority)}/projects/{Uri.EscapeDataString(p)}/devices/{d}"
            : null;
    }
}
