using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>Common single-result JSON process protocol used by Cursor and Droid.</summary>
internal static class JsonCliBackend
{
    const int MaxOutputBytes = 4 * 1024 * 1024;
    const int MaxResultChars = 1024 * 1024;

    internal static IBackendRun Start(string executable, string name, BackendRequest request, IReadOnlyList<string> args) =>
        new Run(StartProcess(executable, name, request, args), name, request);

    /// <summary>Starts the CLI with redirected pipes, its own process group and the run's orphan mark.</summary>
    internal static Process StartProcess(string executable, string name, BackendRequest request, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (request.WorkingDirectory is { } cwd) { info.WorkingDirectory = cwd; }
        foreach (var arg in args) { info.ArgumentList.Add(arg); }
        ManagedChildContext.ClearInheritedIdentity(info);
        if (request.LongPaths) { GitLongPaths.Apply(info.Environment); }
        UnattendedGit.Apply(info.Environment, request.Options);
        OrphanedBackendProcess.Mark(info, request.Correlation);
        WindowsCliLaunch.Configure(info, name, executable == name);
        try
        {
            AgentTeamForge.Business.Features.Processes.NonInteractiveProcess.OwnProcessGroup(info);
            return OrphanedBackendProcess.Start(info, request.Correlation) ?? throw new BackendNotStartedException($"{name} did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new BackendNotStartedException($"{name} could not be started", ex);
        }
    }

    sealed class Run(Process process, string name, BackendRequest request) : IBackendRun
    {
        readonly Stream _stdout = new CapturingReadStream(process.StandardOutput.BaseStream, "stdout", request.Output);
        readonly Task<string> _stderr = BackendSessionErrors.ReadStderrAsync(
            new CapturingReadStream(process.StandardError.BaseStream, "stderr", request.Output));
        bool _deliveryFailed;
        public bool DeliveryFailed => _deliveryFailed;

        public int? ProcessId => process.Id;
        public bool OwnedChildAlive => !process.HasExited;

        public async Task DeliverAsync(CancellationToken cancellationToken)
        {
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(request.Instruction), cancellationToken);
                await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
                process.StandardInput.Close();
            }
            catch (IOException) { _deliveryFailed = true; }
        }

        public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_deliveryFailed)
            {
                TerminateOwnedChild();
                yield return new BackendEvidence.ProtocolError("backend_delivery_failed");
                yield break;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            var oversized = false;
            int read;
            while ((read = await _stdout.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read <= MaxOutputBytes) { buffer.Write(chunk, 0, read); }
                else { oversized = true; }
            }
            await process.WaitForExitAsync(cancellationToken);
            var stderr = await _stderr.WaitAsync(cancellationToken);
            // Only a failed run is inspected: stderr of a non-zero exit, or the CLI's own is_error record.
            var reported = oversized ? null : ErrorResult(buffer.ToArray());
            var login = (process.ExitCode != 0 ? BackendLoginErrors.Inspect(name, stderr) : null)
                ?? BackendLoginErrors.Inspect(name, reported);
            if (login is not null)
            {
                BackendLoginErrors.Report(request.Output, login);
                yield return login;
                yield break;
            }
            if (process.ExitCode != 0)
            {
                if (request.ResumeSessionId is not null && BackendSessionErrors.IsExpired(stderr))
                {
                    yield return new BackendEvidence.ProtocolError("session_expired");
                    yield break;
                }
                // The CLI's own error first: stderr can hold an unrelated warning.
                yield return new BackendEvidence.AgentError(name + "_error",
                    !string.IsNullOrWhiteSpace(reported) ? reported : !string.IsNullOrWhiteSpace(stderr) ? stderr : "");
                yield break;
            }
            if (oversized)
            {
                yield return new BackendEvidence.ProtocolError("backend_malformed_output");
                yield break;
            }
            var evidence = Interpret(request.Correlation, buffer.ToArray(), request.ResumeSessionId);
            foreach (var item in evidence) { yield return item; }
        }

        public void TerminateOwnedChild() => OwnedProcessTermination.Kill(process);

        public async ValueTask DisposeAsync()
        {
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { TerminateOwnedChild(); }
            process.Dispose();
        }
    }

    /// <summary>The CLI's own error text from an <c>is_error</c> result record; a successful reply is never inspected.</summary>
    static string? ErrorResult(byte[] output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True
                && root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String
                ? result.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<BackendEvidence> Interpret(string correlation, byte[] output, string? expectedSession)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.GetString() != "result")
            {
                return [new BackendEvidence.ProtocolError("backend_malformed_output")];
            }
            var session = root.TryGetProperty("session_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
            if (expectedSession is not null && session != expectedSession)
            {
                return [new BackendEvidence.ProtocolError("session_expired")];
            }
            if (root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True)
            {
                return [new BackendEvidence.AgentError("agent_error", root.TryGetProperty("result", out var detail) ? detail.ToString() : "")];
            }
            if (root.TryGetProperty("subtype", out var subtype) && subtype.ValueKind == JsonValueKind.String && subtype.GetString() != "success")
            {
                return [new BackendEvidence.AgentError("agent_error", subtype.GetString()!)];
            }
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(session))
            {
                return [new BackendEvidence.ProtocolError("backend_malformed_output")];
            }
            var value = result.GetString()!;
            return [new BackendEvidence.Ack(correlation), new BackendEvidence.Session(correlation, session),
                new BackendEvidence.Result(correlation, value.Length > MaxResultChars ? value[..MaxResultChars] : value)];
        }
        catch (JsonException)
        {
            return [new BackendEvidence.ProtocolError("backend_malformed_output")];
        }
    }
}
