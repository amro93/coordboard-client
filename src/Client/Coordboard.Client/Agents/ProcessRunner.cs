using System.Diagnostics;
using System.Threading.Channels;

namespace Coordboard.Client.Agents;

public interface IProcessRunner
{
    IAgentProcess Start(ProcessSpec spec);
}

/// <summary>A started agent process: merged stdout/stderr lines, exit code, kill.</summary>
public interface IAgentProcess : IDisposable
{
    ChannelReader<string> Output { get; }

    Task<int> Exit { get; }

    void Kill();
}

public sealed class SystemProcessRunner : IProcessRunner
{
    public IAgentProcess Start(ProcessSpec spec)
    {
        var psi = new ProcessStartInfo(CommandResolver.Resolve(spec.FileName))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(spec.WorkDir) ? Environment.CurrentDirectory : spec.WorkDir,
        };
        foreach (var a in spec.Args)
        {
            psi.ArgumentList.Add(a);
        }

        foreach (var (k, v) in spec.Env)
        {
            psi.Environment[k] = v;
        }

        return new SystemAgentProcess(psi, spec.StdIn);
    }

    private sealed class SystemAgentProcess : IAgentProcess
    {
        private readonly Process _process;
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SystemAgentProcess(ProcessStartInfo psi, string? stdin)
        {
            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => Line(e.Data);
            _process.ErrorDataReceived += (_, e) => Line(e.Data);
            _process.Exited += (_, _) =>
            {
                _process.WaitForExit(); // drains the async output readers
                _output.Writer.TryComplete();
                _exit.TrySetResult(_process.ExitCode);
            };
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            if (stdin is not null)
            {
                _process.StandardInput.Write(stdin);
            }

            _process.StandardInput.Close();
        }

        public ChannelReader<string> Output => _output.Reader;

        public Task<int> Exit => _exit.Task;

        public void Kill()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // already gone
            }
        }

        public void Dispose() => _process.Dispose();

        private void Line(string? data)
        {
            if (data is not null)
            {
                _output.Writer.TryWrite(data);
            }
        }
    }
}

/// <summary>Finds a bare command on PATH (on Windows also trying PATHEXT, so npm's <c>claude.cmd</c> is found).</summary>
public static class CommandResolver
{
    public static string Resolve(string command) => TryFind(command) ?? command;

    /// <summary>The full path of a command on PATH, or null when it is not installed.</summary>
    public static string? TryFind(string command)
    {
        if (Path.IsPathRooted(command) || command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
        {
            return File.Exists(command) ? command : null;
        }

        var exts = OperatingSystem.IsWindows() && !Path.HasExtension(command)
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim('"'), command + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
