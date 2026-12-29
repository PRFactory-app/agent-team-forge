using System.Diagnostics;
using System.Text;

namespace AgentTeamForge.Tests.Support;

/// <summary>A fake CLI script that a test writes and then executes.</summary>
public static class FakeExecutable
{
    /// <summary>
    /// Writes an owner-only executable. On Unix a child process writes it: a parallel test's fork would inherit
    /// a write fd of ours for a moment, and exec of the script then fails with ETXTBSY.
    /// </summary>
    public static void Write(string path, string content)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, content);
            return;
        }

        var start = new ProcessStartInfo("/bin/sh", ["-c", "cat > \"$1\" && chmod 700 \"$1\"", "sh", path])
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            UseShellExecute = false,
        };
        start.Environment["LC_ALL"] = "C";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("/bin/sh did not start");
        IOException? broken = null;
        try
        {
            process.StandardInput.Write(content);
            process.StandardInput.Close();
        }
        catch (IOException exception)
        {
            // The shell exited before it read all of a large script; its error text says why.
            broken = exception;
        }

        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || broken is not null)
        {
            throw new InvalidOperationException($"writing {path} failed with exit code {process.ExitCode}: {error.Trim()}", broken);
        }
    }
}
