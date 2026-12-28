using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents.Claude;

/// <summary>What the installed Claude Code says about itself: its version and the names of its options (without dashes).</summary>
public sealed record ClaudeHelpText(string? Version, IReadOnlySet<string> Options);

/// <summary>
/// CB-3616: which start options the installed Claude Code has, from its own <c>--help</c>: read once per program and version, in
/// at most <see cref="Limit"/>. A read that fails is tried again after <see cref="RetryAfter"/>.
/// </summary>
public sealed partial class ClaudeHelp(Func<string, string, CancellationToken, Task<string?>>? run = null, TimeProvider? clock = null)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    private readonly Func<string, string, CancellationToken, Task<string?>> _run = run ?? RunAsync;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string Stamp, ClaudeHelpText? Text, DateTimeOffset At)> _read = new(StringComparer.Ordinal);

    /// <summary>What is known already, without starting anything.</summary>
    public ClaudeHelpText? Known(string? program) =>
        program is not null && _read.TryGetValue(program, out var known) && known.Stamp == Stamp(program) ? known.Text : null;

    /// <summary>The installed program's options; null when it can't say.</summary>
    public async Task<ClaudeHelpText?> ReadAsync(string? program, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(program)) return null;
        var stamp = Stamp(program);
        if (_read.TryGetValue(program, out var known) && known.Stamp == stamp
            && (known.Text is not null || _clock.GetUtcNow() - known.At < RetryAfter))
        {
            return known.Text;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        string?[] said;
        try
        {
            said = await Task.WhenAll(_run(program, "--help", limit.Token), _run(program, "--version", limit.Token)).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is OperationCanceledException or Win32Exception or IOException or InvalidOperationException)
        {
            said = [null, null];
        }

        var options = Parse(said[0]);
        var text = options.Count == 0 ? null : new ClaudeHelpText(said[1] is { } v && VersionNumber().Match(v) is { Success: true } m ? m.Value : null, options);
        _read[program] = (stamp, text, _clock.GetUtcNow());
        return text;
    }

    /// <summary>The option names at the start of each line of a help text; names inside a sentence are not options.</summary>
    internal static IReadOnlySet<string> Parse(string? help)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in (help ?? "").Split('\n'))
        {
            if (OptionLine().Match(line) is not { Success: true } m) continue;
            foreach (Capture c in m.Groups["name"].Captures) names.Add(c.Value);
        }

        return names;
    }

    /// <summary>The program behind links, with its size and time (npm: its package file), so an update is seen.</summary>
    private static string Stamp(string program)
    {
        try
        {
            var file = new FileInfo(program);
            if (file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target) file = target;
            var package = Path.Combine(file.DirectoryName ?? "", "node_modules", "@anthropic-ai", "claude-code", "package.json");
            var changed = File.Exists(package) ? File.GetLastWriteTimeUtc(package).Ticks : 0;
            return file.Exists ? $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{changed}" : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static async Task<string?> RunAsync(string program, string argument, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
            InheritedHandles = [],
        };
        psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi);
        if (process is null) return null;
        try
        {
            process.StandardInput.Close();
            var errors = process.StandardError.ReadToEndAsync(ct);
            var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode == 0 ? output : null;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
                // it has ended
            }

            throw;
        }
    }

    // "  -c, --continue   Continue ..." and "  --allowedTools, --allowed-tools <tools...>": indented by a few spaces only.
    [GeneratedRegex(@"^\s{1,8}(?:-\w, )?--(?<name>[A-Za-z][\w-]*)(?:, --(?<name>[A-Za-z][\w-]*))*")]
    private static partial Regex OptionLine();

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionNumber();
}
