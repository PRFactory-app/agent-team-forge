using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>
/// Headless Claude Code: one <c>claude -p --output-format stream-json --verbose</c> process per
/// turn. The instruction travels on stdin (not argv) so Start does not deliver
/// it; a follow-up resumes the native session with <c>--resume</c>. A new
/// session gets its id up front (<c>--session-id</c>), so it is recorded before
/// the turn ends and a stopped or timed-out turn can still be followed up.
/// </summary>
public sealed class ClaudeCodeBackend(string executable = "claude") : IJobBackend
{
    /// <summary>Upper bound on one stream-json line.</summary>
    public const int MaxOutputBytes = 4 * 1024 * 1024;

    public IBackendRun Start(BackendRequest request)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var sessionId = request.ResumeSessionId ?? Guid.NewGuid().ToString();
        if (request.Sandbox is not null) { SandboxEnvironment.Restrict(info.Environment); }
        foreach (var argument in Arguments(request, sessionId))
        {
            info.ArgumentList.Add(argument);
        }

        if (request.WorkingDirectory is { } cwd)
        {
            info.WorkingDirectory = cwd;
        }
        ManagedChildContext.ClearInheritedIdentity(info);
        if (request.LongPaths) { GitLongPaths.Apply(info.Environment); }
        UnattendedGit.Apply(info.Environment, request.Options);
        OrphanedBackendProcess.Mark(info, request.Correlation);
        WindowsCliLaunch.Configure(info, "claude", executable == "claude");

        Process process;
        try
        {
            AgentTeamForge.Business.Features.Processes.NonInteractiveProcess.OwnProcessGroup(info);
            process = OrphanedBackendProcess.Start(info, request.Correlation) ?? throw new BackendNotStartedException("claude did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new BackendNotStartedException("claude could not be started", ex);
        }

        return new ClaudeRun(process, request.Correlation, sessionId, Encoding.UTF8.GetBytes(request.Instruction),
            request.ResumeSessionId is null, request.WorkingDirectory ?? Environment.CurrentDirectory, request.Output);
    }

    /// <summary>
    /// Managed workers run unattended: AskUserQuestion would wait forever for a human, so every
    /// ATF-launched Claude argv disables it. Keep it before the prompt; the option takes a list.
    /// </summary>
    internal static readonly string[] DisallowedToolArguments = ["--disallowed-tools", "AskUserQuestion"];

    internal static List<string> Arguments(BackendRequest request, string sessionId)
    {
        List<string> arguments = ["-p", "--output-format", "stream-json", "--verbose"];
        arguments.AddRange(request.Sandbox?.ClaudeArguments() ?? ["--dangerously-skip-permissions"]);
        arguments.AddRange(DisallowedToolArguments);
        arguments.AddRange(ManagedChildContext.Arguments("claude", request.ManagedMcpConfig));
        foreach (var part in request.Options.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Split('=', 2) is ["model", { Length: > 0 } model])
            {
                arguments.AddRange(["--model", model]);
            }

            if (part.Split('=', 2) is ["effort", { Length: > 0 } effort])
            {
                arguments.AddRange(["--effort", effort]);
            }
        }
        arguments.AddRange(request.ResumeSessionId is null ? ["--session-id", sessionId] : ["--resume", sessionId]);
        return arguments;
    }

    sealed class ClaudeRun(Process process, string correlation, string sessionId, byte[] instruction, bool newSession, string workingDirectory,
        Action<string, ReadOnlyMemory<byte>>? output) : IBackendRun
    {
        readonly Process _process = process;
        readonly Stream _stdout = new CapturingReadStream(process.StandardOutput.BaseStream, "stdout", output);
        readonly Task<string> _stderrDrain = BackendSessionErrors.ReadStderrAsync(new CapturingReadStream(process.StandardError.BaseStream, "stderr", output));
        bool _deliveryFailed;
        public bool DeliveryFailed => _deliveryFailed;

        public int? ProcessId => _process.Id;
        public bool OwnedChildAlive => !_process.HasExited;

        public async Task DeliverAsync(CancellationToken cancellationToken)
        {
            try
            {
                var stdin = _process.StandardInput.BaseStream;
                await stdin.WriteAsync(instruction, cancellationToken);
                await stdin.FlushAsync(cancellationToken);
                _process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The child started, so the effect is uncertain; surfaced as a protocol error.
                _deliveryFailed = true;
            }
        }

        public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_deliveryFailed)
            {
                TerminateOwnedChild();
                yield return new BackendEvidence.ProtocolError(!newSession && await BackendSessionErrors.HasExpiredDiagnosticAsync(_stderrDrain, cancellationToken)
                    ? "session_expired" : "backend_delivery_failed");
                yield break;
            }

            // Known before the turn ends: a stopped turn stays resumable.
            yield return new BackendEvidence.Session(correlation, sessionId);
            var final = Array.Empty<byte>();
            string? apiError = null;
            string? apiErrorText = null;
            var apiErrorSeen = false;
            var rateLimited = false;
            DateTimeOffset? reset = null;
            await foreach (var line in ReadLinesAsync(_stdout, cancellationToken))
            {
                if (line is null)
                {
                    output?.Invoke("status", "[stdout line omitted: too large]\n"u8.ToArray());
                    continue;
                }
                try
                {
                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("type", out var type) && type.ValueEquals("result"))
                    {
                        final = line;
                    }
                    else if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("is_api_error_message", out var isApiError)
                        && isApiError.ValueKind == JsonValueKind.True)
                    {
                        apiErrorSeen = true;
                        apiError = document.RootElement.TryGetProperty("error", out var error)
                            && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                        apiErrorText = MessageText(document.RootElement);
                    }
                    else if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("type", out var eventType) && eventType.ValueEquals("rate_limit_event")
                        && document.RootElement.TryGetProperty("rate_limit_info", out var limit)
                        && limit.TryGetProperty("status", out var status) && status.ValueEquals("rejected"))
                    {
                        rateLimited = true;
                        if (limit.TryGetProperty("resetsAt", out var resetsAt) && resetsAt.TryGetInt64(out var epoch))
                        {
                            try { reset = DateTimeOffset.FromUnixTimeSeconds(epoch); }
                            catch (ArgumentOutOfRangeException) { }
                        }
                    }
                }
                catch (JsonException) { }
            }
            // A successful turn may itself mention these phrases; only a turn without a
            // result is checked for a missing native session.
            var interpreted = Interpret(correlation, final, apiError, rateLimited, reset, apiErrorSeen, apiErrorText).ToList();
            if (!newSession && !interpreted.Any(e => e is BackendEvidence.Result)
                && (BackendSessionErrors.IsExpired(Encoding.UTF8.GetString(final))
                    || await BackendSessionErrors.HasExpiredDiagnosticAsync(_stderrDrain, cancellationToken)))
            {
                yield return new BackendEvidence.ProtocolError("session_expired");
                yield break;
            }

            yield return new BackendEvidence.Ack(correlation);
            foreach (var evidence in interpreted)
            {
                if (evidence is not BackendEvidence.Session { SessionId: var reported } || reported != sessionId)
                {
                    yield return evidence;
                }
            }

            yield return new BackendEvidence.EndOfOutput();
        }

        public void TerminateOwnedChild() => OwnedProcessTermination.Kill(_process);

        // --session-id is known before Claude initializes its transcript.
        // A resume sent before that file exists exits without a result.
        public bool Resumable => !newSession || HasTranscript();

        bool HasTranscript()
        {
            var projects = Path.Combine(ClaudeConfigRoot.Resolve(Environment.GetEnvironmentVariable, workingDirectory), "projects");
            try
            {
                return Directory.Exists(projects) && Directory.EnumerateFiles(projects, sessionId + ".jsonl", SearchOption.AllDirectories)
                    .Any(path => new FileInfo(path).Length > 0);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public void InterruptTurn()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!Resumable && DateTime.UtcNow < deadline && !_process.HasExited)
            {
                Thread.Sleep(100);
            }

            TerminateOwnedChild();
        }

        public async ValueTask DisposeAsync()
        {
            var stdoutDrain = DrainAsync(_stdout);
            try
            {
                try
                {
                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    // A closed stdout does not prove that the child has exited.
                    TerminateOwnedChild();
                    try
                    {
                        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
                    }
                    catch (TimeoutException)
                    {
                    }
                }

                try
                {
                    await _stderrDrain.WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (TimeoutException)
                {
                }

                try
                {
                    await stdoutDrain.WaitAsync(TimeSpan.FromSeconds(1));
                }
                catch (TimeoutException)
                {
                }
            }
            finally
            {
                _process.Dispose();
            }
        }

        static async IAsyncEnumerable<byte[]?> ReadLinesAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            var skipping = false;
            int read;
            Exception? failure = null;
            while (true)
            {
                try
                {
                    read = await stream.ReadAsync(chunk, cancellationToken);
                }
                catch (Exception ex)
                {
                    read = 0;
                    failure = ex;
                }
                if (read == 0)
                {
                    break;
                }

                for (var i = 0; i < read; i++)
                {
                    if (chunk[i] == (byte)'\n')
                    {
                        yield return skipping ? null : buffer.ToArray();
                        buffer.SetLength(0);
                        skipping = false;
                    }
                    else if (!skipping)
                    {
                        buffer.WriteByte(chunk[i]);
                        if (buffer.Length > MaxOutputBytes)
                        {
                            buffer.SetLength(0);
                            skipping = true;
                        }
                    }
                }
            }
            if (skipping)
            {
                yield return null;
            }
            else if (buffer.Length > 0)
            {
                yield return buffer.ToArray();
            }
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }
        }

        static async Task DrainAsync(Stream stream)
        {
            var sink = new byte[4096];
            try
            {
                while (await stream.ReadAsync(sink) > 0)
                {
                }
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>The text blocks of an API error event's message; null when it has none.</summary>
    static string? MessageText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content))
        {
            return null;
        }
        var text = content.ValueKind == JsonValueKind.String ? content.GetString()
            : content.ValueKind != JsonValueKind.Array ? null
            : string.Join('\n', content.EnumerateArray()
                .Where(block => block.ValueKind == JsonValueKind.Object && block.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                .Select(block => block.GetProperty("text").GetString()));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>Maps claude's final result event to Session then Result or ProtocolError.</summary>
    internal static IEnumerable<BackendEvidence> Interpret(string correlation, byte[] output, string? apiError = null,
        bool rateLimited = false, DateTimeOffset? reset = null, bool apiErrorSeen = false, string? apiErrorText = null)
    {
        ClaudeResult? result;
        try
        {
            // Some command shims print a status line on stdout before execing claude.
            // Claude's JSON result is a single line, so only skip complete prefix lines.
            var start = 0;
            while (start < output.Length && output[start] != (byte)'{')
            {
                var newline = Array.IndexOf(output, (byte)'\n', start);
                if (newline < 0)
                {
                    break;
                }

                start = newline + 1;
            }

            result = JsonSerializer.Deserialize(output.AsSpan(start), ClaudeJson.Default.ClaudeResult);
        }
        catch (JsonException)
        {
            result = null;
        }

        // Claude can exit directly after an error event. That event is then the only evidence of the failure.
        if (result is null && !rateLimited && !apiErrorSeen)
        {
            yield return new BackendEvidence.ProtocolError("backend_malformed_output");
            yield break;
        }

        if (!string.IsNullOrEmpty(result?.SessionId))
        {
            yield return new BackendEvidence.Session(correlation, result.SessionId);
        }

        // A successful result wins: a rejected window can still be served by overage or a model fallback.
        if (result is { Type: "result", IsError: false, Result: { } text })
        {
            yield return new BackendEvidence.Result(correlation, text);
        }
        else if (rateLimited || apiError == "rate_limit")
        {
            yield return new BackendEvidence.AgentError("agent_rate_limited", RateLimitDetails(reset));
        }
        else if (apiError is "authentication_failed" or "authentication_error" or "not_logged_in" or "unauthorized" or "invalid_api_key"
            || (result is null ? apiErrorText : result.Result)?.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) == true)
        {
            yield return new BackendEvidence.AgentError("agent_login_required", "Claude is not logged in; run `claude` and /login.");
        }
        else if (apiErrorSeen || apiError is not null)
        {
            // The observer keeps the text it had before: the provider's message could look like a usage limit, park the job and
            // start the run again.
            yield return new BackendEvidence.AgentError("agent_api_error",
                apiErrorText ?? (apiError is null ? "" : "Claude API error: " + apiError),
                LimitText: "Claude API error: " + (apiError ?? "api_error"));
        }
        else
        {
            yield return new BackendEvidence.ProtocolError("claude_error:" + (result?.Subtype ?? "unknown"));
        }
    }

    static string RateLimitDetails(DateTimeOffset? reset) => "usage limit reached"
        + (reset is { } at ? "; resets at " + at.ToUniversalTime().ToString("O") : "; reset time unknown");
}

/// <summary>The fields of claude's final stream-json result event that we use.</summary>
public sealed record ClaudeResult(string? Type, string? Subtype, bool IsError, string? Result, string? SessionId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ClaudeResult))]
public sealed partial class ClaudeJson : JsonSerializerContext;
