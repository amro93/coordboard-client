using System.Collections.Concurrent;
using Coordboard.Client.Agents;
using Microsoft.Extensions.Hosting;

namespace Coordboard.Client.Hosting;

/// <summary>
/// CB-2892: ends the pause of an app whose sign-in failed as soon as somebody has signed in to it again. One for the whole
/// computer, like the pause itself (<see cref="MachineSlots"/>).
/// </summary>
public sealed class SignInWatch(MachineSlots slots, AppSignIn signIn, TimeProvider clock, ActivityLog log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>The pauses (app, beginning) in which the app itself has said that it is signed out.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _saidNo = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Asks each app that rests for its sign-in. A "yes" counts only when the sign-in is new since the pause began: the app said
    /// "no" in between, or its saved sign-in changed. Else a sign-in that the provider refuses, but the app still believes in,
    /// would start a run that fails, and tell the project's leads, every few minutes.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        foreach (var (app, since) in slots.SignedOut())
        {
            if (!AppSignIn.CanAsk(app)) continue;
            switch (await signIn.AskAsync(app, ct).ConfigureAwait(false))
            {
                case false:
                    _saidNo[app] = since;
                    break;
                case true when (_saidNo.TryGetValue(app, out var no) && no == since) || signIn.ChangedAt(app) > since:
                    _saidNo.TryRemove(app, out _);
                    log.Write(LogKinds.Info, null, $"{app} is signed in again on this computer: its pause ends");
                    slots.EndSignInPause(app);
                    break;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    log.Write(LogKinds.Error, null, $"sign-in check failed: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }
}
