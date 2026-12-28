using System.Globalization;
using Coordboard.Client.Config;
using Coordboard.Client.Hosting;

namespace Coordboard.Client.Setup;

/// <summary>
/// CB-3462: writes every change of the port in client.json into the client's log, with what changed it. On amro-G3 the
/// number moved from 7788 to 7784 while the client ran, and the log only said "settings, done": nobody could tell which
/// field. Whoever is about to save a port says so first (<see cref="By"/>); a change nobody announced is an edit of the file.
/// </summary>
public sealed class PortChangeLog : IDisposable
{
    public const string SettingsPage = "the settings page";
    public const string Setup = "the setup in the terminal";
    public const string StartOption = "the start option --port";
    public const string FileEdit = "an edit of client.json";

    private readonly ConfigStore _config;
    private readonly ActivityLog _log;
    private readonly Lock _gate = new();
    private int _last;
    private string? _by;

    public PortChangeLog(ConfigStore config, ActivityLog log)
    {
        _config = config;
        _log = log;
        _last = config.Current.Port;
        config.Changed += OnChanged;
    }

    /// <summary>Names the source of the port change that the caller saves next.</summary>
    public void By(string source)
    {
        lock (_gate)
        {
            _by = source;
        }
    }

    /// <summary>A <c>--port</c> at the start saved another number before this client began: logged once it runs.</summary>
    public void StartedWith(int portBefore)
    {
        var now = _config.Current.Port;
        if (portBefore != now)
        {
            _log.Write(LogKinds.Info, null, Line(portBefore, now, StartOption, _config.LocalPort));
        }
    }

    /// <summary>The log line. <paramref name="listening"/>: the port this client goes on listening on.</summary>
    public static string Line(int from, int to, string by, int listening)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"local port in client.json: {from} -> {to}, changed by {by}");
        return listening == to
            ? string.Create(CultureInfo.InvariantCulture, $"{text}; this client listens on {listening}")
            : string.Create(CultureInfo.InvariantCulture, $"{text}; this client goes on listening on {listening} until it is restarted");
    }

    private void OnChanged(ClientConfig next)
    {
        int from;
        string by;
        lock (_gate)
        {
            by = _by ?? FileEdit;
            if (next.Port == _last)
            {
                return; // another setting was saved: the announced source stays for the save that changes the port
            }

            from = _last;
            _last = next.Port;
            _by = null;
        }

        _log.Write(LogKinds.Info, null, Line(from, next.Port, by, _config.LocalPort));
    }

    public void Dispose() => _config.Changed -= OnChanged;
}
