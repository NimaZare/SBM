using System.Diagnostics;

namespace SingBoxManager.Infrastructure;

public interface ICommandRunner
{
    void Run(string executable, int seconds, params string[] args);
}

public sealed class ProcessRunner : ICommandRunner
{
    public void Run(string executable, int seconds, params string[] args)
    {
        var operation = Path.GetFileName(executable);
        if (operation is "docker" or "apt-get" or "systemctl" && args.Length > 0)
            operation += " " + args[0];
        if (operation == "docker pull" && args.Length == 2)
            operation += " " + args[1].Split('@')[0];
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            WorkingDirectory = "/"
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        start.Environment["HOME"] = "/root";
        start.Environment["DEBIAN_FRONTEND"] = "noninteractive";
        start.Environment["LANG"] = "C.UTF-8";
        start.Environment["COMPOSE_DISABLE_ENV_FILE"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new SbmException("Process could not start.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr)
                .WaitAsync(timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            process.WaitForExit(5000);
            throw new SbmException($"{operation} timed out.");
        }
        if (process.ExitCode != 0)
            throw new SbmException($"{operation} failed with exit code {process.ExitCode}.");
    }
}
