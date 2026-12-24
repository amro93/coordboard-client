using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Coordboard.Client.Agents;
using Coordboard.Client.Auth;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;
using Coordboard.Client.Security;
using Coordboard.Client.Server;
using Microsoft.Extensions.Time.Testing;

namespace Coord.Client.Tests;

/// <summary>
/// CB-693: a client service restart used to leave its running Kilo sessions blind: the first sync woke the agents before
/// the pusher was wired, so the wake became "waiting for a session", and no later wake came for work the board had
/// already delivered. The client now re-subscribes (pushes the open work) into every registered session on start.
/// </summary>
public sealed class KiloSessionRestartTests
{
    private const string Handle = "kilo-dev";
    private static readonly CredentialName Key = CredentialKeys.KiloSessionPassword("BIM", "kilo-dev");

    /// <summary>A fake <c>kilo serve</c> that answers the pusher's reads and records the prompts it got.</summary>
    private sealed class FakeKilo : HttpMessageHandler
    {
        public ConcurrentQueue<string> Prompts { get; } = new();
        public string Password { get; init; } = "pw-1";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var auth = request.Headers.Authorization?.Parameter;
            if (auth != Convert.ToBase64String(Encoding.UTF8.GetBytes($"kilo:{Password}")))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path == "/session")
            {
                return Json("""[{"id":"ses_1","tokens":{"input":0,"output":0,"cache":{"read":0,"write":0}}}]""");
            }

            if (path == "/session/status")
            {
                return Json("{}");
            }

            if (path.StartsWith("/session/", StringComparison.Ordinal) && path.EndsWith("/prompt_async", StringComparison.Ordinal))
            {
                Prompts.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class NoWorkspace : IWorkspaceProbe
    {
        public WorkspaceFacts Probe(string dir) => new(false, null, null);

        public bool HasCommit(string dir, string hash) => false;

        public (string Branch, string Ref, string Head)? Trunk(string dir) => null;

        public bool IsOnTrunk(string dir, string hash, string trunkRef) => false;
    }

    private sealed class Harness : IDisposable
    {
        private readonly CredentialVault _store = CredentialVault.InMemory();
        private readonly DeviceKeys _keys;
        private readonly SignInService _signIn;
        private readonly DeviceTokenSource _tokens;

        public Harness()
        {
            Host = new HostHarness(c => c.Agents[Handle] = new AgentLocalConfig
            {
                KiloSessionPort = 47800,
                AttachedOnly = true,
                WorkDir = @"D:\work\kilo-dev",
            });
            Clock = new FakeTimeProvider(HostHarness.Start);
            _keys = new DeviceKeys(_store);
            _tokens = new DeviceTokenSource(Api, Host.Config, _keys, Clock);
            _signIn = new SignInService(Api, Host.Config, _store, Clock);
            Api.PushFactory = _ => Channel.CreateUnbounded<PushEvent>();
            _store.SetStringAsync(Key, "pw-1").GetAwaiter().GetResult();
            Kilo = new FakeKilo();
            Pusher = new KiloSessionPusher(_store, Host.Log, Clock, Kilo) { PollEvery = TimeSpan.FromMilliseconds(20) };
            Device = new DeviceService(Api, Host.Config, _signIn, _keys, _tokens, Clock, Host.Log);
            Push = new PushListener(Api, _tokens, Host.Host, Host.Config, Clock, Host.Log);
            var probe = new NoWorkspace();
            var workspaces = new WorkspaceReporter(Api, _tokens, Host.Config, probe, Clock, Host.Log);
            var trunk = new TrunkVerifier(Api, _tokens, Host.Config, probe, Host.Log);
            var builder = new AgentReportBuilder(Host.Host, Host.Config, probe, Clock, kiloBusy: Pusher.IsBusy);
            var reports = new ClientReporter(Api, Host.Config, builder, Clock, Host.Log);
            Worker = new ClientWorker(Device, Push, Host.Host, Api, _tokens, Host.Config, Host.Log, workspaces, trunk, reports,
                kiloPusher: Pusher);
        }

        public HostHarness Host { get; }
        public FakeServerApi Api => Host.Api;
        public FakeTimeProvider Clock { get; }
        public FakeKilo Kilo { get; }
        public KiloSessionPusher Pusher { get; }
        public DeviceService Device { get; }
        public PushListener Push { get; }
        public ClientWorker Worker { get; }

        public static Harness Create()
        {
            var h = new Harness();
            using var key = DeviceKeys.Generate();
            h._keys.SaveAsync(CredentialKeys.DeviceKey(h.Host.Config.Current.ServerUri!, h.Host.Config.Current.Project!), key).GetAwaiter().GetResult();
            h._store.SetStringAsync(CredentialKeys.RefreshToken(h.Host.Config.Current.ServerUri!), "refresh").GetAwaiter().GetResult();
            h.Api.AgentList.Add(new AgentInfo(Guid.NewGuid(), Handle, "Kilo", "kilo", null, ["builder"], false, false, null));
            return h;
        }

        public void Dispose()
        {
            Worker.Dispose();
            _tokens.Dispose();
            _signIn.Dispose();
            Host.Dispose();
        }
    }

    [Fact]
    public async Task A_client_restart_pushes_the_open_work_into_a_registered_kilo_session()
    {
        using var h = Harness.Create();

        await h.Worker.StartAsync(default);
        try
        {
            await HostHarness.Eventually(() => !h.Kilo.Prompts.IsEmpty, timeoutMs: 5000);

            h.Kilo.Prompts.TryDequeue(out var body).ShouldBeTrue();
            body!.ShouldContain("board_inbox");
            h.Host.Config.Current.Agents[Handle].KiloSessionPort.ShouldBe(47800);
            h.Host.Host.IsAttachedOnly(Handle).ShouldBeTrue();
        }
        finally
        {
            await h.Worker.StopAsync(default);
        }
    }
}