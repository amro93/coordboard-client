using System.Net;
using System.Net.Sockets;
using Coordboard.Client.Config;
using Coordboard.Client.Setup;
using Shouldly;
using Xunit;

namespace Coord.Client.Tests;

/// <summary>
/// <c>--port N</c> on serve, connect and setup: a whole number from 1024 to 65535, saved in client.json and refused
/// when another program already listens on 127.0.0.1:N.
/// </summary>
public sealed class PortOptionTests
{
    private static ConfigStore NewStore(out string dir)
    {
        dir = Directory.CreateTempSubdirectory("cb-port-option-").FullName;
        return new ConfigStore(Path.Combine(dir, "client.json"), new ClientConfig());
    }

    [Fact]
    public async Task A_port_is_validated_saved_and_absent_leaves_the_current_one()
    {
        var store = NewStore(out var dir);
        try
        {
            var absent = await PortOption.ApplyAsync(store, ["--server", "https://board.test", "--project", "BIM"], isFree: _ => true);

            absent.Ok.ShouldBeTrue(absent.Error);
            absent.Requested.ShouldBeFalse();
            store.Current.Port.ShouldBe(7788);

            var serve = await PortOption.ApplyAsync(store, ["--port", "8099"], isFree: _ => true);

            serve.Ok.ShouldBeTrue(serve.Error);
            (serve.Port, serve.Requested).ShouldBe((8099, true));
            store.Current.Port.ShouldBe(8099);

            // connect and setup pass their own flags beside --port; the same helper saves it.
            var connect = await PortOption.ApplyAsync(store, ["--server", "https://board.test", "--project", "BIM", "--port", "9100"], isFree: _ => true);
            connect.Ok.ShouldBeTrue(connect.Error);
            store.Current.Port.ShouldBe(9100);
            var setup = await PortOption.ApplyAsync(store, ["--yes", "--app", "claude-code", "--port", "9200"], isFree: _ => true);
            setup.Ok.ShouldBeTrue(setup.Error);
            store.Current.Port.ShouldBe(9200);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("80")]
    [InlineData("1023")]
    [InlineData("65536")]
    [InlineData("70000")]
    [InlineData("abc")]
    [InlineData("80.5")]
    [InlineData("-1")]
    public async Task A_port_outside_1024_to_65535_or_not_a_number_is_refused_and_not_saved(string value)
    {
        var store = NewStore(out var dir);
        try
        {
            var result = await PortOption.ApplyAsync(store, ["--port", value], isFree: _ => throw new InvalidOperationException("must not probe"));

            result.Ok.ShouldBeFalse();
            result.Error.ShouldNotBeNull().ShouldContain("--port");
            store.Current.Port.ShouldBe(7788);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_port_without_a_value_is_refused_and_not_saved()
    {
        var store = NewStore(out var dir);
        try
        {
            var result = await PortOption.ApplyAsync(store, ["--port"]);

            result.Ok.ShouldBeFalse();
            result.Error.ShouldNotBeNull().ShouldContain("--port needs a number");
            store.Current.Port.ShouldBe(7788);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_port_used_by_another_program_is_refused_and_not_saved()
    {
        var store = NewStore(out var dir);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var busy = ((IPEndPoint)listener.LocalEndpoint).Port;
            var result = await PortOption.ResolveAsync(["--port", busy.ToString(System.Globalization.CultureInfo.InvariantCulture)], 7788,
                isCoordboardClient: _ => Task.FromResult(false));
            // Use the real Apply with the real socket check too: another program listens there (not a coordboard-client API).
            var applied = await PortOption.ApplyAsync(store, ["--port", busy.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                isCoordboardClient: _ => Task.FromResult(false));

            result.Ok.ShouldBeFalse();
            result.Error.ShouldNotBeNull().ShouldContain("used by another program");
            applied.Ok.ShouldBeFalse();
            applied.Error.ShouldNotBeNull().ShouldContain($"{busy}");
            store.Current.Port.ShouldBe(7788);
            PortOption.IsFree(busy).ShouldBeFalse();
            listener.Stop();
            PortOption.IsFree(busy).ShouldBeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task A_port_that_answers_as_a_coordboard_client_is_accepted_for_the_already_running_check()
    {
        var store = NewStore(out var dir);
        try
        {
            var result = await PortOption.ApplyAsync(store, ["--port", "8099"], isFree: _ => false, isCoordboardClient: _ => Task.FromResult(true));

            result.Ok.ShouldBeTrue(result.Error);
            store.Current.Port.ShouldBe(8099);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
