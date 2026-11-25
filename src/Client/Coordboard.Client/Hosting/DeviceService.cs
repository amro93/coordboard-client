using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Security;
using Coordboard.Client.Server;

namespace Coordboard.Client.Hosting;

public static class DeviceStatuses
{
    public const string NotConfigured = "not configured";
    public const string SignedOut = "signed out";
    public const string NotEnrolled = "not enrolled";
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Revoked = "revoked";
    public const string Unreachable = "unreachable";
}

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
        Status = result.Status == "approved" ? DeviceStatuses.Approved : DeviceStatuses.Pending;
        log.Write(LogKinds.Info, null, $"device enrolled as \"{name}\" ({result.Status}), fingerprint {result.Fingerprint}");
        return result;
    }

    public async Task<string> RefreshStatusAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        if (!cfg.IsConfigured)
        {
            return Status = DeviceStatuses.NotConfigured;
        }

        if (cfg.DeviceId is not { } deviceId)
        {
            return Status = await signIn.IsSignedInAsync(ct) ? DeviceStatuses.NotEnrolled : DeviceStatuses.SignedOut;
        }

        try
        {
            var token = await deviceTokens.GetAsync(ct);
            var info = await api.GetDeviceAsync(token, cfg.Project!, deviceId, ct);
            LastSeenAt = info.LastSeenAt;
            LastError = null;
            return Status = info.Status;
        }
        catch (ServerApiException e) when (e.Status is 400 or 401 or 403)
        {
            // The device token is refused while the device is pending or revoked: ask as the person.
            deviceTokens.Invalidate();
            try
            {
                var userToken = await signIn.GetAccessTokenAsync(ct);
                var info = await api.GetDeviceAsync(userToken, cfg.Project!, deviceId, ct);
                LastError = null;
                return Status = info.Status;
            }
            catch (Exception inner) when (inner is NotSignedInException or ServerApiException)
            {
                LastError = e.Message;
                return Status = DeviceStatuses.Pending;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LastError = e.Message;
            return Status = DeviceStatuses.Unreachable;
        }
    }

    /// <summary>New key, signed by the new key and sent with the old key's device token; no re-approval (SOP 04).</summary>
    public async Task<string> RotateAsync(CancellationToken ct)
    {
        var cfg = config.Current;
        var deviceId = cfg.DeviceId ?? throw new InvalidOperationException("This device is not enrolled.");
        var keyName = CredentialKeys.DeviceKey(cfg.ServerUri!, cfg.Project!);
        var deviceToken = await deviceTokens.GetAsync(ct);
        using var newKey = DeviceKeys.Generate();
        var proof = Jws.RotationProof(newKey, deviceId, clock.GetUtcNow());
        var fingerprint = await api.RotateKeyAsync(deviceToken, deviceId, DeviceKeys.PublicKeySpki(newKey), proof, ct);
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

    /// <summary>Where a project admin approves this device (server board UI).</summary>
    public string? ApprovalUrl()
    {
        var cfg = config.Current;
        return cfg.ServerUri is { } s && cfg.Project is { } p && cfg.DeviceId is { } d
            ? $"{s.GetLeftPart(UriPartial.Authority)}/projects/{Uri.EscapeDataString(p)}/devices/{d}"
            : null;
    }
}
