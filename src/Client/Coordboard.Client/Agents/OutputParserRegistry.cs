namespace Coordboard.Client.Agents;

/// <summary>
/// One app output format's parser: a stable key (the adapter's <c>parser</c> setting), whether its output shows every
/// tool call, and how one output line is read into a <see cref="RunUsage"/>.
/// </summary>
public interface IOutputParser
{
    string Key { get; }

    bool CountsToolCalls { get; }

    void ParseLine(string line, RunUsage usage);
}

/// <summary>The parsers the client knows, looked up by their key (<c>claude-stream-json</c>, <c>goose-stream-json</c>, ...).</summary>
public interface IOutputParserRegistry
{
    IReadOnlyList<IOutputParser> All { get; }

    /// <summary>The parser for <paramref name="key"/> (case-insensitive), or null when no parser has that key.</summary>
    IOutputParser? For(string? key);
}

public sealed class OutputParserRegistry : IOutputParserRegistry
{
    private readonly Dictionary<string, IOutputParser> _parsers;

    public OutputParserRegistry(IEnumerable<IOutputParser> parsers)
    {
        _parsers = new Dictionary<string, IOutputParser>(StringComparer.OrdinalIgnoreCase);
        foreach (var parser in parsers)
        {
            if (!_parsers.TryAdd(parser.Key, parser))
            {
                throw new ArgumentException($"Duplicate output parser key '{parser.Key}'.", nameof(parsers));
            }
        }
    }

    /// <summary>The built-in parsers, for code paths constructed without DI (tests, reports).</summary>
    public static OutputParserRegistry Default { get; } = new([.. CreateDefault()]);

    public static IEnumerable<IOutputParser> CreateDefault()
    {
        yield return new ClaudeStreamJsonParser();
        yield return new CodexJsonParser();
        yield return new KiloJsonParser();
        yield return new OpenCodeJsonParser();
        yield return new AntigravityStreamJsonParser();
        yield return new GooseStreamJsonParser();
        yield return new TextOutputParser();
    }

    public IReadOnlyList<IOutputParser> All => [.. _parsers.Values];

    public IOutputParser? For(string? key) =>
        key is { Length: > 0 } && _parsers.TryGetValue(key.Trim(), out var parser) ? parser : null;
}

/// <summary>Claude Code <c>--output-format stream-json</c>.</summary>
public sealed class ClaudeStreamJsonParser : IOutputParser
{
    public string Key => "claude-stream-json";

    public bool CountsToolCalls => true;

    public void ParseLine(string line, RunUsage usage) => OutputParsers.ParseClaudeStreamJson(line, usage);
}

/// <summary>Codex <c>exec --json</c>.</summary>
public sealed class CodexJsonParser : IOutputParser
{
    public string Key => "codex-json";

    public bool CountsToolCalls => true;

    public void ParseLine(string line, RunUsage usage) => OutputParsers.ParseCodexJson(line, usage);
}

/// <summary>Kilo Code <c>run --format json</c>.</summary>
public sealed class KiloJsonParser : IOutputParser
{
    public string Key => "kilo-json";

    public bool CountsToolCalls => true;

    public void ParseLine(string line, RunUsage usage) => OutputParsers.ParseKiloJson(line, usage);
}

/// <summary>OpenCode <c>run --format json</c>.</summary>
public sealed class OpenCodeJsonParser : IOutputParser
{
    public string Key => "opencode-json";

    public bool CountsToolCalls => true;

    public void ParseLine(string line, RunUsage usage) => OutputParsers.ParseOpenCodeJson(line, usage);
}

/// <summary>Antigravity <c>agy --output-format stream-json</c>.</summary>
public sealed class AntigravityStreamJsonParser : IOutputParser
{
    public string Key => "antigravity-stream-json";

    public bool CountsToolCalls => true;

    public void ParseLine(string line, RunUsage usage) => OutputParsers.ParseAntigravityStreamJson(line, usage);
}

/// <summary>Goose <c>run --output-format stream-json</c>.</summary>
public sealed class GooseStreamJsonParser : IOutputParser
{
    public string Key => "goose-stream-json";

    public bool CountsToolCalls => true;

    public void ParseLine(string line, RunUsage usage) => OutputParsers.ParseGooseStreamJson(line, usage);
}

/// <summary>Plain text (and the fallback for an unknown parser key): the last non-empty line is the agent's text.</summary>
public sealed class TextOutputParser : IOutputParser
{
    public string Key => "text";

    public bool CountsToolCalls => false;

    public void ParseLine(string line, RunUsage usage)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            usage.LastText = line.Trim();
        }
    }
}
