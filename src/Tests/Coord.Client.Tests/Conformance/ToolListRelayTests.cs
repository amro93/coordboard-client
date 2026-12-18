using Coordboard.Client.Proxy;

namespace Coord.Client.Tests.Conformance;

/// <summary>CB-408: the board's tools-changed mark becomes notifications/tools/list_changed; initialize advertises it.</summary>
public sealed class ToolListRelayTests
{
    [Fact]
    public void Only_a_result_with_the_mark_counts_as_changed()
    {
        ToolListRelay.Changed("""{"jsonrpc":"2.0","id":3,"result":{"content":[],"_meta":{"coordboard/tools_changed":{"added":["merge_claim"]}}}}""").ShouldBeTrue();
        ToolListRelay.Changed("""{"jsonrpc":"2.0","id":3,"result":{"content":[],"_meta":{"coordboard/new_work":{"messages":1}}}}""").ShouldBeFalse();
        ToolListRelay.Changed("""{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"coordboard/tools_changed"}]}}""").ShouldBeFalse("the words in a text are not the mark");
        ToolListRelay.Changed("""{"jsonrpc":"2.0","id":3,"result":{"_meta":{"coordboard/tools_changed":false}}}""").ShouldBeFalse();
        ToolListRelay.Changed("not json coordboard/tools_changed").ShouldBeFalse();
        ToolListRelay.AnyChanged("event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"_meta\":{\"coordboard/tools_changed\":{}}}}\n\n", "text/event-stream").ShouldBeTrue();
    }

    [Fact]
    public void Initialize_advertises_list_changed_and_other_messages_pass_unchanged()
    {
        var init = """{"jsonrpc":"2.0","id":0,"result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":false}},"serverInfo":{"name":"coordboard"}}}""";
        ToolListRelay.AdvertiseListChanged(init).ShouldContain("\"listChanged\":true");
        var call = """{"jsonrpc":"2.0","id":2,"result":{"content":[{"type":"text","text":"capabilities"}]}}""";
        ToolListRelay.AdvertiseListChanged(call).ShouldBeSameAs(call);
        var noTools = """{"jsonrpc":"2.0","id":0,"result":{"capabilities":{"prompts":{}}}}""";
        ToolListRelay.AdvertiseListChanged(noTools).ShouldBeSameAs(noTools);
    }
}
