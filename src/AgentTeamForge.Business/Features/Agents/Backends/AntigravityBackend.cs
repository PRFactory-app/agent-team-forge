using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Business.Features.Agents.Backends;

/// <summary>Antigravity CLI in stream-json mode: one user event on stdin, one result event on stdout, no follow-ups.</summary>
public sealed class AntigravityBackend(string executable = "agy") : IJobBackend
{
    const int MaxLineBytes = 4 * 1024 * 1024;
    const int MaxResultChars = 1024 * 1024;
    const int MaxStderrChars = 4096;

    public IBackendRun Start(BackendRequest request) =>
        new Run(JsonCliBackend.StartProcess(executable, "agy", request, BuildArguments(request)), request);

    /// <summary>The slug already names the effort, so there is no separate effort argument.</summary>
    internal static List<string> BuildArguments(BackendRequest request)
    {
        List<string> args = ["--input-format", "stream-json", "--output-format", "stream-json", "--dangerously-skip-permissions"];
        if (JobOptions.Read(request.Options, "model") is { Length: > 0 } slug) { args.AddRange(["--model", slug]); }
        return args;
    }

    sealed class Run(Process process, BackendRequest request) : IBackendRun
    {
        readonly Stream _stdout = new CapturingReadStream(process.StandardOutput.BaseStream, "stdout", request.Output);
        readonly Task<string> _stderr = ReadStderrAsync(
            new CapturingReadStream(process.StandardError.BaseStream, "stderr", request.Output));
        bool _deliveryFailed;
        public bool DeliveryFailed => _deliveryFailed;

        public int? ProcessId => process.Id;
        public bool OwnedChildAlive => !process.HasExited;

        public async Task DeliverAsync(CancellationToken cancellationToken)
        {
            // The CLI exits early when it is signed out. The evidence below then names the reason, not the broken pipe.
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(UserEvent(request.Instruction), cancellationToken);
                await process.StandardInput.BaseStream.FlushAsync(cancellationToken);
                process.StandardInput.Close();
            }
            catch (IOException) { _deliveryFailed = true; }
        }

        public async IAsyncEnumerable<BackendEvidence> ReadEvidenceAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var (result, oversized) = await ReadResultAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var stderr = (await _stderr.WaitAsync(cancellationToken)).Trim();
            if (!_deliveryFailed && !oversized && process.ExitCode == 0 && result is { Status: "SUCCESS" })
            {
                var response = result.Response ?? "";
                yield return new BackendEvidence.Ack(request.Correlation);
                yield return new BackendEvidence.Result(request.Correlation, response.Length > MaxResultChars ? response[..MaxResultChars] : response);
                yield break;
            }
            if ((BackendLoginErrors.Inspect("agy", stderr) ?? BackendLoginErrors.Inspect("agy", result?.Error)) is { } login)
            {
                BackendLoginErrors.Report(request.Output, login);
                yield return login;
                yield break;
            }
            yield return new BackendEvidence.AgentError("antigravity_error",
                oversized ? "agy wrote an output line larger than 4 MiB"
                : result?.Error is { Length: > 0 } error ? error
                : stderr.Length > 0 ? stderr
                : $"agy ended with status {result?.Status ?? "none"} and exit code {process.ExitCode}");
        }

        /// <summary>Reads stdout to its end and keeps the last result event.</summary>
        async Task<(TurnResult? Result, bool Oversized)> ReadResultAsync(CancellationToken cancellationToken)
        {
            TurnResult? result = null;
            var oversized = false;
            using var line = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await _stdout.ReadAsync(chunk, cancellationToken)) > 0)
            {
                var start = 0;
                while (start < read)
                {
                    var newline = Array.IndexOf(chunk, (byte)'\n', start, read - start);
                    var end = newline < 0 ? read : newline;
                    if (line.Length + end - start > MaxLineBytes) { oversized = true; }
                    else { line.Write(chunk, start, end - start); }
                    if (newline >= 0)
                    {
                        result = ParseResult(line) ?? result;
                        line.SetLength(0);
                    }
                    start = end + 1;
                }
            }
            return (ParseResult(line) ?? result, oversized);
        }

        public void TerminateOwnedChild() => OwnedProcessTermination.Kill(process);

        public async ValueTask DisposeAsync()
        {
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { TerminateOwnedChild(); }
            process.Dispose();
        }
    }

    /// <summary>The start of stderr, plus the first sign-in line when it comes later. The rest is drained, not kept.</summary>
    static async Task<string> ReadStderrAsync(Stream stream)
    {
        var head = new StringBuilder();
        var line = new StringBuilder();
        string? login = null;
        var discarded = false;
        var overlong = false;
        // A part of an overlong line can start or end inside a credential, so only the sign-in phrase of such a line is kept.
        void Inspect() => login ??= BackendLoginErrors.Inspect("agy", line.ToString()) is null ? null
            : overlong ? "authentication required" : line.ToString();
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var chunk = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(chunk)) > 0)
            {
                discarded |= read > MaxStderrChars - head.Length;
                head.Append(chunk, 0, Math.Min(read, MaxStderrChars - head.Length));
                foreach (var c in chunk.AsSpan(0, read))
                {
                    if (c == '\n') { Inspect(); line.Clear(); overlong = false; continue; }
                    if (line.Length == 2 * MaxStderrChars)
                    {
                        // A line without an end is inspected in overlapping parts.
                        overlong = true;
                        Inspect();
                        line.Remove(0, MaxStderrChars);
                    }
                    line.Append(c);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        Inspect();
        var text = discarded ? FailureText.EndAtCut(head.ToString()) : head.ToString();
        return login is null || BackendLoginErrors.Inspect("agy", text) is not null ? text : text + "\n" + login;
    }

    sealed record TurnResult(string? Status, string? Response, string? Error);

    static byte[] UserEvent(string instruction)
    {
        using var buffer = new MemoryStream();
        // Plain UTF-8 instead of \u escapes keeps a long non-ASCII instruction small.
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("event", "user");
            json.WriteStartObject("message");
            json.WriteString("content", instruction);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    /// <summary>The result of a <c>result</c> event; null for every other line.</summary>
    static TurnResult? ParseResult(MemoryStream line)
    {
        try
        {
            using var document = JsonDocument.Parse(line.GetBuffer().AsMemory(0, (int)line.Length));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "event") != "result") { return null; }
            return root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                ? new(Text(result, "status"), Text(result, "response"), Text(result, "error")) : new(null, null, null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var text) && text.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? text.ToString() : null;
}
