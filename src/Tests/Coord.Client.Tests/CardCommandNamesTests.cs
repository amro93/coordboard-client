using System.Net;
using System.Text;
using System.Text.Json;
using Coordboard.Client;
using Coordboard.Client.Agents;
using Coordboard.Client.Config;
using Coordboard.Client.Local;

namespace Coord.Client.Tests;

/// <summary>
/// CB-3067 (review round 1): the name of an acceptance command is chosen by the card's author too. It reaches the owner's
/// terminal, the block reason and the log only when every sign of it is shown; and the start of a run is still remembered
/// after many cards.
/// </summary>
public sealed class CardCommandNamesTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Local(object body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json"),
            });
    }

    private static ConfigStore Store() =>
        new(null, new ClientConfig { Server = "https://board.test", Project = "BIM", DeviceName = "Office PC" });

    private static string Spec(string name) =>
        JsonSerializer.Serialize(new { verify = new { build = "b", test = "t" }, acceptance = new[] { new { name, command = "c" } } });

    private static async Task<(int Code, string Out, string Err)> RunAsync(ConfigStore store, object answer, params string[] args)
    {
        using var http = new HttpClient(new Local(answer)) { BaseAddress = new Uri("http://127.0.0.1:7788") };
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await CardCommandsCommand.ExecuteAsync(args, store, output, error, false, new StringReader("yes\n"), http);
        return (code, output.ToString(), error.ToString());
    }

    public static TheoryData<string> HiddenNames => new()
    {
        "a\u001b[8m", // an escape sequence
        "a\nb", // a line break
        "a\u202e", // a change of writing direction
        "a\u200b", // a character of no width
        "smoke\u3164", // a filler letter: shown as nothing
        "a\u00a0b", // a space that is not the space key's
        "\u0301", // a combining mark with nothing to sit on
    };

    [Theory]
    [MemberData(nameof(HiddenNames))]
    public async Task A_name_with_a_sign_that_is_not_shown_is_replaced_by_the_commands_place(string name)
    {
        var store = Store();
        var commands = CardCommands.OfSpec(Spec(name));

        commands.Select(c => c.Gate).ShouldBe(["build", "test", "acceptance[1]"]);

        // The terminal: approve prints the place, never the name.
        var answer = new CardCommandsAnswer("BIM", "Office PC", "BIM-1", "board", CardCommandsLocal.Rows(store.Current, commands), null);
        var (code, output, err) = await RunAsync(store, answer, "approve", "BIM-1");
        code.ShouldBe(0);
        output.ShouldContain("  acceptance[1]: c");
        (output + err).ShouldNotContain(name);

        // The block reason and the log line carry the gate of the refusal.
        var refusal = CardCommands.Check(new ClientConfig { Project = "BIM", DeviceName = "Office PC", CardCommandsAllowed = ["b", "t"] }, "BIM-1", commands, null);
        refusal.ShouldNotBeNull();
        refusal.Gate.ShouldBe("acceptance[1]");
        ($"{refusal.Gate}: {refusal.Reason}").ShouldNotContain(name);
    }

    [Fact]
    public void A_name_that_is_shown_in_full_is_kept_and_unnamed_commands_are_counted_with_the_replaced_ones()
    {
        var spec = JsonSerializer.Serialize(new
        {
            acceptance = new[]
            {
                new { name = "smoke test", command = "c1" }, new { name = "a\u202e", command = "c2" }, new { name = "", command = "c3" },
                new { name = "héllo-2", command = "c4" },
            },
        });

        CardCommands.OfSpec(spec).Select(c => c.Gate).ShouldBe(["smoke test", "acceptance[1]", "acceptance[2]", "héllo-2"]);
    }

    [Theory]
    [InlineData("a\u001b[8m")]
    [InlineData("a\nb")]
    [InlineData("a\u202e")]
    public async Task The_terminal_prints_no_name_or_card_key_it_was_handed_with_such_a_sign(string name)
    {
        // What a running client of another build, or a file written before, could hand over: the terminal checks again.
        var store = Store();
        var rows = new List<CommandRow> { new(name, "c", false, null) };

        var (code, output, err) = await RunAsync(store, new CardCommandsAnswer("BIM", "Office PC", "BIM-1" + name, "board", rows, null), "approve", "BIM-1");
        code.ShouldBe(0);
        output.ShouldContain("  (name not shown): c");
        output.ShouldContain("Commands of BIM-1,");
        output.ShouldContain("Move BIM-1 to To do");
        (output + err).ShouldNotContain(name);
        store.Current.CardCommandsAllowed.ShouldBe(["c"]);

        var overview = new CardCommandsOverview("BIM", "Office PC", [], [new WaitingRow("BIM-2" + name, DateTimeOffset.UnixEpoch, "coordboard-client card-commands approve BIM-2", rows)]);
        var (_, shown, showErr) = await RunAsync(store, overview, "show");
        shown.ShouldContain("  (name not shown): c");
        shown.ShouldContain("Waits for your yes: (a card whose key is not shown)");
        (shown + showErr).ShouldNotContain(name);
    }

    [Theory]
    [InlineData("dotnet test\u3164")] // a filler letter
    [InlineData("dotnet\u00a0test")] // a no-break space
    [InlineData("dotnet\u2003test")] // a wide space
    [InlineData("dotnet\u2800test")] // an empty braille pattern
    [InlineData("\u0301dotnet test")] // a combining mark at the start
    [InlineData("dotnet \u0301test")] // and after a space
    public void A_command_with_a_sign_that_shows_as_nothing_cannot_be_allowed(string text)
    {
        CardCommands.Unshowable(text).ShouldBe("it has a sign that is not shown");
        CardCommands.IsAllowed(new ClientConfig { CardCommandsAllowed = [text] }, text).ShouldBeFalse();
    }

    // Review round 2 (claude-ba): signs above U+FFFF are two halves in a .NET string, so they are looked at as one sign,
    // and the signs Unicode calls "default ignorable" are refused by name: some of them count as marks on a letter.
    [Theory]
    [InlineData("dotnet test\U000E0041")] // a tag letter
    [InlineData("dotnet test\U000E0001")] // the language tag
    [InlineData("dotnet test\U000E0100")] // a variation selector of the supplement
    [InlineData("dotnet test\U000F0000")] // private use, plane 15
    [InlineData("dotnet test\U00100000")] // private use, plane 16
    [InlineData("dotnet test\U0001D173")] // a musical format sign
    [InlineData("dotnet test\U000E0FFF")] // not assigned, in the ignorable block
    [InlineData("dotnet test\U0003FFFD")] // not assigned, up there
    [InlineData("dotnet test\uFE0F")] // a variation selector on a letter
    [InlineData("dotnet t\u034Fest")] // the combining grapheme joiner
    [InlineData("dotnet test\u180B")] // a Mongolian variation selector
    [InlineData("dotnet test\u17B4")] // a Khmer vowel that is not shown
    [InlineData("dotnet test\u200B")] // a character of no width (was refused before too)
    [InlineData("dotnet\u00ADtest")] // a soft hyphen
    [InlineData("dotnet test\U0001BCA0")] // a shorthand format sign
    public void A_sign_that_is_not_shown_is_refused_also_above_the_first_plane_and_when_it_counts_as_a_mark(string text)
    {
        CardCommands.Unshowable(text).ShouldBe("it has a sign that is not shown");
        CardCommands.IsAllowed(new ClientConfig { CardCommandsAllowed = [text] }, text).ShouldBeFalse();
        CardCommands.OfSpec(Spec(text)).Last().Gate.ShouldBe("acceptance[1]"); // the same for a name
    }

    [Fact]
    public void Half_of_a_pair_on_its_own_is_refused()
    {
        CardCommands.Unshowable("dotnet test\uD83D").ShouldBe("it has a sign that is not shown");
        CardCommands.Unshowable("\uDE80dotnet test").ShouldBe("it has a sign that is not shown");
    }

    [Theory]
    [InlineData("echo 🚀 && make")] // a sign above U+FFFF that is shown, without a selector
    [InlineData("echo 𝒳")] // a mathematical letter up there
    [InlineData("echo 𠀀")] // a Han letter of plane 2
    public void A_sign_above_the_first_plane_that_is_shown_can_still_be_allowed(string text)
    {
        CardCommands.Unshowable(text).ShouldBeNull();
    }

    [Theory]
    [InlineData("dotnet test -c Release")]
    [InlineData("./prüfe.sh --größe 3")] // letters with marks written as one sign
    [InlineData("./pru\u0308fe.sh")] // and a mark that sits on its letter
    [InlineData("echo \"日本語\" && make")]
    public void An_ordinary_command_can_still_be_allowed(string text)
    {
        CardCommands.Unshowable(text).ShouldBeNull();
    }

    [Fact]
    public void The_start_of_every_new_run_is_remembered_after_two_hundred_cards()
    {
        var ledger = new CardCommandLedger();
        for (var i = 1; i <= 210; i++)
        {
            ledger.Start("BIM", $"BIM-{i}", 1, "f" + i);
            ledger.StartOf("BIM", $"BIM-{i}", 1).ShouldBe("f" + i, $"card {i}");
        }

        // The oldest ones made room, the newest 200 are all there.
        for (var i = 1; i <= 10; i++) ledger.StartOf("BIM", $"BIM-{i}", 1).ShouldBeNull($"card {i}");
        for (var i = 11; i <= 210; i++) ledger.StartOf("BIM", $"BIM-{i}", 1).ShouldBe("f" + i, $"card {i}");

        // A card that starts again counts as new: it is not the next one to go.
        ledger.Start("BIM", "BIM-11", 2, "again");
        ledger.Start("BIM", "BIM-300", 1, "f300");
        ledger.StartOf("BIM", "BIM-11", 2).ShouldBe("again");
        ledger.StartOf("BIM", "BIM-12", 1).ShouldBeNull();
        ledger.StartOf("BIM", "BIM-13", 1).ShouldBe("f13");
    }

    [Fact]
    public void The_order_of_the_starts_outlives_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb3067-" + Guid.NewGuid().ToString("N"));
        try
        {
            var file = Path.Combine(dir, CardCommandLedger.FileName);
            var first = new CardCommandLedger(file);
            for (var i = 1; i <= 200; i++) first.Start("BIM", $"BIM-{i}", 1, "f" + i);

            var restarted = new CardCommandLedger(file);
            for (var i = 201; i <= 205; i++)
            {
                restarted.Start("BIM", $"BIM-{i}", 1, "f" + i);
                restarted.StartOf("BIM", $"BIM-{i}", 1).ShouldBe("f" + i, $"card {i}");
            }

            for (var i = 1; i <= 5; i++) restarted.StartOf("BIM", $"BIM-{i}", 1).ShouldBeNull($"card {i}");
            restarted.StartOf("BIM", "BIM-6", 1).ShouldBe("f6");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
