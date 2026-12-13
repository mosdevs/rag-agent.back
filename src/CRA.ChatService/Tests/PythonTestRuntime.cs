using System.ComponentModel;
using System.Diagnostics;

namespace CRA.ChatService.Tests;

internal static class PythonTestRuntime
{
    private static readonly Lazy<string> Interpreter = new(Resolve);
    public static string Executable => Interpreter.Value;

    private static string Resolve()
    {
        if (Environment.GetEnvironmentVariable("CRA_TEST_PYTHON") is { Length: > 0 } configured)
        {
            if (Path.IsPathFullyQualified(configured) && File.Exists(configured)) return configured;
            throw new InvalidOperationException("CRA_TEST_PYTHON must identify an existing absolute Python executable.");
        }
        string[] names = OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3", "python"];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            foreach (var name in names)
            {
                var candidate = Path.GetFullPath(Path.Combine(directory.Trim('"'), name));
                if (File.Exists(candidate) && CanRun(candidate)) return candidate;
            }
        }
        throw new InvalidOperationException("Install Python 3 on PATH or set CRA_TEST_PYTHON to its absolute executable path.");
    }

    private static bool CanRun(string executable)
    {
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("import sys; sys.exit(0 if sys.version_info.major == 3 else 1)");
            using var process = Process.Start(start);
            if (process is null) return false;
            if (process.WaitForExit(10_000)) return process.ExitCode == 0;
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            return false;
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}
