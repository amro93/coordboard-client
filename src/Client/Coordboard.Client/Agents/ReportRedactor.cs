using System.Text;
using System.Text.RegularExpressions;

namespace Coordboard.Client.Agents;

/// <summary>
/// CB-357: masks what could be a secret in a command line the client reports (a wrapper's command, the app's command):
/// the value after a flag or a <c>name=value</c> whose name says token, key, secret, password or credential, a bearer
/// token, and well-known key shapes (sk-…, ghp_…, github_pat_…, xox?-…, AKIA…, JWTs, the client's own cbl_ tokens).
/// The report never carries environment variables or file contents; this covers what a person typed on a command line.
/// </summary>
public static partial class ReportRedactor
{
    public const string Mask = "[REDACTED]";

    /// <summary>The longest command line kept (the rest is cut with an ellipsis).</summary>
    public const int MaxLength = 1000;

    public static string? Redact(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.ReplaceLineEndings(" ").Trim();
        s = SecretArgument().Replace(s, m => m.Groups[1].Value + Mask);
        s = SecretFlagSpace().Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + Mask);
        s = Bearer().Replace(s, m => m.Groups[1].Value + Mask);
        s = SecretAssignment().Replace(s, m => m.Groups[1].Value + Mask);
        s = KnownKey().Replace(s, Mask);
        return s.Length > MaxLength ? s[..(MaxLength - 1)] + "…" : s;
    }

    /// <summary>
    /// CB-1716: masks secrets in a tool's input before it leaves the device (a console permission request's preview):
    /// the same patterns as <see cref="Redact"/>, plus JSON properties whose name says token, key, secret, password or
    /// credential; lines are kept and nothing is cut (the caller clips).
    /// </summary>
    public static string RedactKeepLines(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var s = JsonSecret().Replace(text, m => m.Groups[1].Value + "\"" + Mask + "\"");
        s = SecretArgument().Replace(s, m => m.Groups[1].Value + Mask);
        s = SecretFlagSpace().Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + Mask);
        s = Bearer().Replace(s, m => m.Groups[1].Value + Mask);
        s = SecretAssignment().Replace(s, m => m.Groups[1].Value + Mask);
        return KnownKey().Replace(s, Mask);
    }

    /// <summary>
    /// CB-3617: whether an option's name says that its value is a secret. The patterns here find a secret by the name in front of it,
    /// so a value that travels without its name is hidden by this, and as a whole.
    /// </summary>
    public static bool NamesSecret(string name) => SecretName().IsMatch(name);

    /// <summary>CB-3631: one argument of a list, masked. <c>--password=two words</c> is one value to its end there: no quotes say so.</summary>
    public static string RedactArgument(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        var m = SecretListArgument().Match(argument);
        return m.Success ? m.Value + Mask : RedactKeepLines(argument);
    }

    /// <summary>A command and its arguments as one line (arguments with spaces quoted), secrets masked.</summary>
    public static string? CommandLine(string fileName, IEnumerable<string> args) => Redact(JoinCommandLine(fileName, args));

    /// <summary>CB-722: true when the joined command line contains a secret that <see cref="Redact"/> would mask.</summary>
    internal static bool ContainsSecret(string fileName, IEnumerable<string> args)
    {
        var s = JoinCommandLine(fileName, args).ReplaceLineEndings(" ").Trim();
        return s.Length > 0 && (SecretFlagSpace().IsMatch(s) || Bearer().IsMatch(s) || SecretAssignment().IsMatch(s) || KnownKey().IsMatch(s));
    }

    private static string JoinCommandLine(string fileName, IEnumerable<string> args)
    {
        var sb = new StringBuilder(Quote(fileName));
        foreach (var a in args)
        {
            sb.Append(' ').Append(Quote(a));
        }

        return sb.ToString();
    }

    public static string Quote(string arg) =>
        arg.Length == 0 ? "\"\"" : arg.Any(c => char.IsWhiteSpace(c) || c == '"') ? "\"" + arg.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"" : arg;

    [GeneratedRegex(@"^--?[\w.-]*(?:token|key|secret|password|passwd|pwd|credential|auth)[\w.-]*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretListArgument();

    [GeneratedRegex(@"token|key|secret|password|passwd|pwd|credential|auth", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    // "--password=VALUE WITH SPACES": one quoted argument, hidden to its closing quote (CB-3617)
    [GeneratedRegex(@"(?<=^|\s)""(--?[\w.-]*(?:token|key|secret|password|passwd|pwd|credential|auth)[\w.-]*=)(?:\\""|[^""])*""", RegexOptions.IgnoreCase)]
    private static partial Regex SecretArgument();

    // Between a name and its value here: spaces and tabs, never a line break. In a command of several lines the next line is a
    // command of its own, and who approves it has to see it (CB-3631).

    // --api-key VALUE, -token VALUE, --password "VALUE" (the flag's own name says what follows)
    [GeneratedRegex(@"(?<=^|\s)(--?[\w-]*(?:token|key|secret|password|passwd|pwd|credential|auth)[\w-]*)([^\S\r\n]+)(""[^""]*""|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretFlagSpace();

    // --token=VALUE, API_KEY=VALUE, password:VALUE
    [GeneratedRegex(@"((?:^|[\s""'])-{0,2}[\w.-]*(?:token|key|secret|password|passwd|pwd|credential|auth)[\w.-]*[^\S\r\n]*[=:][^\S\r\n]*)(?!Bearer\s|Basic\s|\[REDACTED\])(""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignment();

    // CB-1716: "api_key": "VALUE", "password":"VALUE" (a JSON property whose name says what its value is)
    [GeneratedRegex(@"(""[\w.-]*(?:token|key|secret|password|passwd|pwd|credential|auth)[\w.-]*""\s*:\s*)""(?:[^""\\]|\\.)*""", RegexOptions.IgnoreCase)]
    private static partial Regex JsonSecret();

    [GeneratedRegex(@"(\b(?:Bearer|Basic|token)[^\S\r\n]+)[\w.~+/=-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\b(?:sk-[\w-]{8,}|ghp_\w{8,}|gho_\w{8,}|github_pat_\w{8,}|xox[abprs]-[\w-]{8,}|AKIA[0-9A-Z]{12,}|cbl_[\w-]{8,}|cb[spd]_[\w-]{8,}|eyJ[\w-]{6,}\.[\w-]{6,}\.[\w-]+)")]
    private static partial Regex KnownKey();
}
