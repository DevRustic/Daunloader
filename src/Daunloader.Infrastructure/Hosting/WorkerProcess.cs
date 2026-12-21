// Starts and stops plugin workers and manages their communication pipes.
using System.Diagnostics;
using System.IO.Pipes;

namespace Daunloader.Hosting;

internal sealed class WorkerProcess(Process process, Stream input, Stream output, Action? cleanup = null) : IDisposable
{
    internal Stream Input => input;
    internal Stream Output => output;
    internal int Id => process.Id;
    internal bool Exited => process.HasExited;

    internal static WorkerProcess Start(string plugin)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "PluginHost");
        var executable = Path.Combine(dir, "Daunloader.PluginHost");
        if (OperatingSystem.IsWindows()) return WindowsSandbox.Start(dir, executable + ".exe", plugin);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        start.Environment["LANG"] = "C.UTF-8";
        var child = Process.Start(start) ?? throw new IOException("Plugin worker unavailable.");
        return new(child, child.StandardOutput.BaseStream, child.StandardInput.BaseStream);
    }

    internal void Stop()
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        Stop();
        input.Dispose();
        output.Dispose();
        if (cleanup != null && process.WaitForExit(1000)) cleanup();
        process.Dispose();
    }
}
