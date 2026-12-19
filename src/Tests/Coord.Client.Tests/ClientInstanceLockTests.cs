using Coordboard.Client.Hosting;

namespace Coord.Client.Tests;

public sealed class ClientInstanceLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"coordboard-lock-{Guid.NewGuid():N}");

    private string Config => Path.Combine(_dir, "client.json");

    [Fact]
    public void A_second_start_with_the_same_config_does_not_get_the_lock()
    {
        using var first = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero);
        first.ShouldNotBeNull();
        first.Path.ShouldBe(Path.Combine(_dir, ClientInstanceLock.FileName));

        ClientInstanceLock.TryAcquire(Config, TimeSpan.FromMilliseconds(300)).ShouldBeNull();
    }

    [Fact]
    public void The_lock_is_free_again_once_the_client_lets_go()
    {
        ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero)!.Dispose();
        using var again = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero);
        again.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_start_waits_for_a_client_that_is_handing_over()
    {
        var first = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero)!;
        var release = Task.Run(async () =>
        {
            await Task.Delay(300);
            first.Dispose();
        });

        using var next = ClientInstanceLock.TryAcquire(Config, TimeSpan.FromSeconds(5));
        await release;
        next.ShouldNotBeNull();
    }

    [Fact]
    public void Clients_with_different_configs_run_side_by_side()
    {
        using var a = ClientInstanceLock.TryAcquire(Config, TimeSpan.Zero);
        using var b = ClientInstanceLock.TryAcquire(Path.Combine(_dir, "other", "client.json"), TimeSpan.Zero);
        a.ShouldNotBeNull();
        b.ShouldNotBeNull();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
