using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Coordboard.Client.Security;

namespace Coordboard.Client.Proxy;

/// <summary>What a local agent token stands for: one run of one agent session in one project.</summary>
public sealed record AgentBinding(string Project, string Handle, Guid SessionId, Guid RunId)
{
    /// <summary>
    /// CB-3489: the token of an open console. When the board has ended its session, the client gives the console a new one by
    /// itself. A run or an attached chat is not renewed: a newer session took its place on purpose.
    /// </summary>
    public bool Console { get; init; }
}

/// <summary>
/// Random local tokens handed to agent processes through <c>COORDBOARD_AGENT_TOKEN</c>. They are
/// only meaningful to this client (the proxy maps them to an agent session) and die with the run.
/// Stored by SHA-256 so the table never holds the token itself.
/// </summary>
public sealed class LocalTokenRegistry
{
    private const string Prefix = "cbl_";
    private readonly ConcurrentDictionary<string, AgentBinding> _byHash = new(StringComparer.Ordinal);

    internal int Count => _byHash.Count;

    public string Issue(AgentBinding binding)
    {
        var token = Prefix + Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        _byHash[Hash(token)] = binding;
        return token;
    }

    /// <summary>
    /// Puts back a token issued before a client restart, by its hash (SOP 25 "Hand-started runs"): the process
    /// that holds the token keeps working without attaching again. Only the hash is ever saved.
    /// </summary>
    public void Restore(string tokenHash, AgentBinding binding) => _byHash[tokenHash] = binding;

    /// <summary>The SHA-256 hash a token is kept under (the only form that is saved).</summary>
    public static string HashOf(string token) => Hash(token);

    public void RevokeHash(string tokenHash) => _byHash.TryRemove(tokenHash, out _);

    public bool TryResolve(string? token, out AgentBinding binding)
    {
        binding = default!;
        if (string.IsNullOrEmpty(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (_byHash.TryGetValue(Hash(token), out var found))
        {
            binding = found;
            return true;
        }

        return false;
    }

    /// <summary>
    /// CB-3489: the token stands for another board session of the same agent from now on. False when the token is gone
    /// (revoked) or was moved already.
    /// </summary>
    public bool TryMove(string token, Guid from, Guid to)
    {
        var hash = Hash(token);
        return _byHash.TryGetValue(hash, out var held) && held.SessionId == from
            && _byHash.TryUpdate(hash, held with { SessionId = to }, held);
    }

    public void Revoke(string token) => _byHash.TryRemove(Hash(token), out _);

    public int RevokeAgent(string handle)
    {
        var n = 0;
        foreach (var kv in _byHash.Where(kv => string.Equals(kv.Value.Handle, handle, StringComparison.Ordinal)).ToList())
        {
            if (_byHash.TryRemove(kv.Key, out _))
            {
                n++;
            }
        }

        return n;
    }

    public void RevokeAll() => _byHash.Clear();

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
