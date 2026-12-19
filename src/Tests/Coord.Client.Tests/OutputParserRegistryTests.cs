using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// The output-parser registry: one class per app output format, looked up by the adapter's <c>parser</c> key; the
/// template adapter no longer switches on the key itself.
/// </summary>
public sealed class OutputParserRegistryTests
{
    [Fact]
    public void The_default_registry_has_one_parser_per_key_with_the_right_tool_count_flag()
    {
        var registry = OutputParserRegistry.Default;

        registry.All.Select(p => p.Key).Order(StringComparer.Ordinal)
            .ShouldBe(["antigravity-stream-json", "claude-stream-json", "codex-json", "goose-stream-json", "kilo-json", "opencode-json", "text"]);
        registry.For("claude-stream-json")!.ShouldBeOfType<ClaudeStreamJsonParser>();
        registry.For("CLAUDE-STREAM-JSON")!.ShouldBeOfType<ClaudeStreamJsonParser>();
        registry.For("codex-json")!.ShouldBeOfType<CodexJsonParser>();
        registry.For("kilo-json")!.ShouldBeOfType<KiloJsonParser>();
        registry.For("opencode-json")!.ShouldBeOfType<OpenCodeJsonParser>();
        registry.For("antigravity-stream-json")!.ShouldBeOfType<AntigravityStreamJsonParser>();
        registry.For("goose-stream-json")!.ShouldBeOfType<GooseStreamJsonParser>();
        registry.For("text")!.ShouldBeOfType<TextOutputParser>();
        registry.For("no-such-parser").ShouldBeNull();
        registry.For(null).ShouldBeNull();

        registry.For("claude-stream-json")!.CountsToolCalls.ShouldBeTrue();
        registry.For("kilo-json")!.CountsToolCalls.ShouldBeTrue();
        registry.For("opencode-json")!.CountsToolCalls.ShouldBeTrue();
        registry.For("antigravity-stream-json")!.CountsToolCalls.ShouldBeTrue();
        registry.For("goose-stream-json")!.CountsToolCalls.ShouldBeTrue();
        registry.For("codex-json")!.CountsToolCalls.ShouldBeTrue();
        registry.For("text")!.CountsToolCalls.ShouldBeFalse();
    }

    [Fact]
    public void The_parsers_delegate_to_the_existing_static_parsers()
    {
        var usage = new RunUsage();
        OutputParserRegistry.Default.For("goose-stream-json")!.ParseLine(
            """{"type":"complete","total_tokens":13,"input_tokens":10,"output_tokens":3}""", usage);
        (usage.TokensIn, usage.TokensOut, usage.ContextTokens).ShouldBe((10L, 3L, 13L));

        var text = new RunUsage();
        OutputParserRegistry.Default.For("text")!.ParseLine("  hello  ", text);
        text.LastText.ShouldBe("hello");
        var blank = new RunUsage();
        OutputParserRegistry.Default.For("text")!.ParseLine("   ", blank);
        blank.LastText.ShouldBeNull();
    }

    [Fact]
    public void TemplateAdapter_takes_its_parser_from_the_registry_and_falls_back_to_text_for_an_unknown_key()
    {
        var fake = new FakeParser("custom-json");
        var registry = new OutputParserRegistry([fake, new TextOutputParser()]);
        var adapter = new TemplateAdapter("custom", new AdapterConfig { Command = "x", Parser = "custom-json" }, registry);
        var usage = new RunUsage();

        adapter.CountsToolCalls.ShouldBeTrue();
        adapter.ParseLine("a line", usage, DateTimeOffset.UnixEpoch);
        fake.Lines.ShouldBe(["a line"]);
        usage.LastText.ShouldBe("from fake");

        var fallback = new TemplateAdapter("unknown", new AdapterConfig { Command = "x", Parser = "not-registered" }, registry);
        fallback.CountsToolCalls.ShouldBeFalse();
        var fallbackUsage = new RunUsage();
        fallback.ParseLine("  plain  ", fallbackUsage, DateTimeOffset.UnixEpoch);
        fallbackUsage.LastText.ShouldBe("plain");
    }

    [Fact]
    public void AdapterFactory_uses_the_injected_registry()
    {
        var fake = new FakeParser("custom-json");
        var config = new ConfigStore(null, new ClientConfig { Adapters = { ["custom"] = new AdapterConfig { Command = "x", Parser = "custom-json" } } });
        var factory = new AdapterFactory(config, new OutputParserRegistry([fake, new TextOutputParser()]));
        var adapter = factory.For("custom");
        var usage = new RunUsage();

        adapter.ParseLine("hello", usage, DateTimeOffset.UnixEpoch);

        fake.Lines.ShouldBe(["hello"]);
        usage.LastText.ShouldBe("from fake");
    }

    [Fact]
    public void Duplicate_parser_keys_are_refused()
    {
        Should.Throw<ArgumentException>(() => new OutputParserRegistry([new TextOutputParser(), new TextOutputParser()]))
            .Message.ShouldContain("text");
    }

    private sealed class FakeParser(string key) : IOutputParser
    {
        public List<string> Lines { get; } = [];

        public string Key => key;

        public bool CountsToolCalls => true;

        public void ParseLine(string line, RunUsage usage)
        {
            Lines.Add(line);
            usage.LastText = "from fake";
        }
    }
}
