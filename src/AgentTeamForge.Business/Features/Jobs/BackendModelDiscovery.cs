using System.Diagnostics;
using System.Globalization;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Processes;
using AgentTeamForge.Business.Features.Wake;
using System.Text.Json;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Bounded, single-flight CLI catalog lookup per backend. A catalog is reused
/// for a few minutes so a CLI upgrade is noticed without a daemon restart; an
/// unknown (failed or empty) catalog is retried sooner. A Codex or Cursor
/// caller waits for a due lookup. Pi answers slowly, so its list is read in the
/// background: callers get the last known list, and a failed read keeps it.
/// </summary>
public sealed class BackendModelDiscovery
{
    static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    static readonly TimeSpan DefaultPiTimeout = TimeSpan.FromSeconds(60);
    static readonly TimeSpan DefaultCatalogTtl = TimeSpan.FromMinutes(5);
    static readonly TimeSpan DefaultUnknownTtl = TimeSpan.FromMinutes(1);
    readonly Dictionary<string, (Lazy<IReadOnlyCollection<string>> Lookup, long Started)> _cache = [];
    readonly Dictionary<string, IReadOnlyCollection<string>> _known = [];
    readonly TimeSpan _timeout;
    readonly TimeSpan _piTimeout;
    readonly TimeSpan _catalogTtl;
    readonly TimeSpan _unknownTtl;
    readonly Func<string, string> _binary;
    readonly Action<string>? _log;

    // The state of the Pi read, guarded by _cache. The list itself is _known["pi"].
    Task _piRead = Task.CompletedTask;
    bool _piReading;
    long? _piStarted;
    PiOutcome _piOutcome;
    string? _piFailure;

    enum PiOutcome { None, Listed, Empty, Failed }

    public BackendModelDiscovery(Action<string>? log = null) : this(DefaultTimeout, backend => backend, log: log) { }

    internal BackendModelDiscovery(TimeSpan timeout, Func<string, string> binary, TimeSpan? catalogTtl = null, TimeSpan? unknownTtl = null,
        Action<string>? log = null, TimeSpan? piTimeout = null)
    {
        _timeout = timeout;
        _piTimeout = piTimeout ?? DefaultPiTimeout;
        _binary = binary;
        _log = log;
        _catalogTtl = catalogTtl ?? DefaultCatalogTtl;
        _unknownTtl = unknownTtl ?? DefaultUnknownTtl;
    }

    public IReadOnlyCollection<string> GetModels(string backend)
    {
        // Not cached: a cached exception would not expire.
        if (backend == "antigravity") { return AntigravityModels(); }
        // Never waits: with no list yet the model is accepted unchecked.
        if (backend == "pi")
        {
            _ = RefreshPi();
            return CachedModels(backend);
        }
        Lazy<IReadOnlyCollection<string>> lookup;
        lock (_cache)
        {
            if (!_cache.TryGetValue(backend, out var entry) || Expired(entry.Lookup, entry.Started))
            {
                entry = (new Lazy<IReadOnlyCollection<string>>(() =>
                {
                    var models = Discover(backend, out _);
                    lock (_cache) { _known[backend] = models; }
                    return models;
                }), Environment.TickCount64);
                _cache[backend] = entry;
            }

            lookup = entry.Lookup;
        }

        // Concurrent callers share the in-flight lookup; nothing is held while it runs.
        return lookup.Value;
    }

    internal TimeSpan TimeoutFor(string backend) => backend == "pi" ? _piTimeout : _timeout;

    /// <summary>The cached list and, for Pi, why it is missing or old. One lock, so the two always agree.</summary>
    public ModelCatalogSnapshot Snapshot(string backend)
    {
        lock (_cache)
        {
            var models = CachedModels(backend);
            return new(models, backend == "pi" ? PiStatus(models.Count > 0) : null);
        }
    }

    ModelCatalogStatus? PiStatus(bool listed) => _piOutcome switch
    {
        PiOutcome.None when _piReading => new("reading", "ATF is reading the Pi model list."),
        PiOutcome.Empty => new("empty", "Pi reported no models."),
        PiOutcome.Failed => new("failed", !listed ? _piFailure!
            : _piFailure + (_piFailure!.EndsWith('.') ? "" : ".") + " The models shown are from an earlier read and may be out of date."),
        _ => null,
    };

    /// <summary>The running Pi read, or a new one when the last one is old enough; a completed task otherwise.</summary>
    Task RefreshPi()
    {
        lock (_cache)
        {
            if (_piReading) { return _piRead; }
            if (_piStarted is { } started && TimeSpan.FromMilliseconds(Environment.TickCount64 - started)
                < (_piOutcome == PiOutcome.Listed ? _catalogTtl : _unknownTtl))
            {
                return Task.CompletedTask;
            }

            _piReading = true;
            _piStarted = Environment.TickCount64;
            return _piRead = Task.Run(ReadPi);
        }
    }

    void ReadPi()
    {
        var models = Discover("pi", out var failure);
        lock (_cache)
        {
            _piReading = false;
            _piFailure = failure;
            _piOutcome = failure is not null ? PiOutcome.Failed : models.Count > 0 ? PiOutcome.Listed : PiOutcome.Empty;
            // A failed read keeps the last good list; with none, the empty result still carries the short reason.
            if (failure is null || CachedModels("pi").Count == 0) { _known["pi"] = models; }
        }
    }

    public IReadOnlyCollection<string> CachedModels(string backend)
    {
        // The last completed lookup, so an in-flight refresh does not blank the catalog.
        lock (_cache) { return _known.GetValueOrDefault(backend) ?? []; }
    }

    /// <summary>Start catalog lookups in the background; a failure leaves that catalog unknown.</summary>
    public Task Warm(IEnumerable<string> backends) =>
        Task.WhenAll(backends.Where(backend => backend is "codex" or "pi" or "cursor").Distinct()
            .Select(backend => backend == "pi" ? RefreshPi() : Task.Run(() => GetModels(backend))));

    bool Expired(Lazy<IReadOnlyCollection<string>> lookup, long started) =>
        lookup.IsValueCreated
        && TimeSpan.FromMilliseconds(Environment.TickCount64 - started) >= (lookup.Value.Count == 0 ? _unknownTtl : _catalogTtl);

    // piFailure: for Pi, the reason a caller may read when the list could not be read; null after an answer.
    IReadOnlyCollection<string> Discover(string backend, out string? piFailure)
    {
        piFailure = null;
        if (backend is not ("codex" or "pi" or "cursor"))
        {
            return [];
        }

        var name = backend == "cursor" ? "cursor-agent" : backend;
        var timeout = TimeoutFor(backend);
        try
        {
            var (exitCode, output, error) = RunCli(_binary(name),
                backend == "codex" ? ["debug", "models"] : ["--list-models"], timeout, name);
            if (exitCode != 0)
            {
                var detail = Excerpt(error);
                piFailure = $"Pi ended with an error (exit code {exitCode})" + (detail.Length == 0 ? "" : ": " + detail);
                return Unreadable(backend, UnreadableModelCollection.ExitedWithError, $" (exit code {exitCode})",
                    // Some CLIs print a sign-in error to stdout only.
                    string.IsNullOrWhiteSpace(error) ? output : error);
            }

            IReadOnlyCollection<string> models;
            if (backend == "pi")
            {
                if (ParsePi(output) is not { } listed)
                {
                    piFailure = "Pi answered, but ATF could not read its model list.";
                    return Unreadable(backend, UnreadableModelCollection.Unreadable, "",
                        string.IsNullOrWhiteSpace(error) ? output : error);
                }
                models = listed;
            }
            else if (backend == "cursor")
            {
                models = [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim().TrimStart('-', '*', ' '))
                    .Where(line => line.Length > 0 && line.Length < 128 && !line.Contains(' '))];
            }
            else
            {
                models = ParseCodex(output);
            }

            return models.Count > 0 ? models : Unreadable(backend, UnreadableModelCollection.NoModels, "", error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = ex switch
            {
                BackendNotStartedException or System.ComponentModel.Win32Exception or IOException => UnreadableModelCollection.NotStarted,
                OperationCanceledException => UnreadableModelCollection.NoAnswer,
                _ => UnreadableModelCollection.Unreadable,
            };
            piFailure = reason switch
            {
                UnreadableModelCollection.NotStarted => "Pi could not be started: " + Excerpt(ex.Message),
                UnreadableModelCollection.NoAnswer => $"Pi did not answer within {timeout.TotalSeconds:0.###} seconds.",
                _ => "Pi answered, but ATF could not read its model list.",
            };
            return Unreadable(backend, reason, "", ex.Message);
        }
    }

    /// <summary>Logs why a list cannot be read. Only the log gets the CLI's own text; the caller sees the fixed reason.</summary>
    UnreadableModelCollection Unreadable(string backend, string reason, string exit, string detail)
    {
        // A logger that throws would be cached by the Lazy in GetModels and never expire, and would end the Pi read.
        try
        {
            _log?.Invoke($"model catalog: {backend} could not be read: {reason}{exit}"
                + (string.IsNullOrWhiteSpace(detail) ? "" : ": " + CodexQueueWake.SafeTail(detail)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return new UnreadableModelCollection(reason);
    }

    /// <summary>CLI text that a caller may see: no colour codes or recognized credentials, and at most 500 characters.</summary>
    static string Excerpt(string text)
    {
        var clean = CodexQueueWake.Redact(PiBackend.StripAnsi(text)).Trim();
        return clean.Length > MaxStatusChars ? clean[..MaxStatusChars] : clean;
    }

    const int MaxStatusChars = 500;

    /// <summary>The slugs of <c>agy models</c>. A failed or empty lookup throws with the CLI's own text, which the caller shows.</summary>
    string[] AntigravityModels()
    {
        (int ExitCode, string Output, string Error) lookup;
        try { lookup = RunCli(ToolExecutable.Resolve(_binary("agy")), ["models"], _timeout); }
        catch (OperationCanceledException) { throw new ArgumentException($"`agy models` did not answer within {_timeout.TotalSeconds:0} s"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new ArgumentException($"`agy models` could not be started: {ex.Message}");
        }
        string[] slugs = [.. lookup.Output.Split('\n')
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .OfType<string>().Where(word => word.StartsWith("gemini-", StringComparison.Ordinal))];
        if (lookup.ExitCode == 0 && slugs.Length > 0) { return slugs; }
        var error = lookup.Error.Trim();
        throw new ArgumentException(error.Length == 0 ? "`agy models` returned no models"
            : "`agy models` failed: " + (error.Length > MaxErrorChars ? error[..MaxErrorChars] + "…" : error));
    }

    const int MaxErrorChars = 2_000;

    /// <summary>Runs one lookup to its end; past the deadline the process is killed and the cancellation is thrown.</summary>
    static (int ExitCode, string Output, string Error) RunCli(string binary, IEnumerable<string> args, TimeSpan timeout, string? kind = null)
    {
        using var process = new Process();
        var started = false;
        try
        {
            process.StartInfo = new ProcessStartInfo(binary)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) { process.StartInfo.ArgumentList.Add(arg); }
            // Finds an npm installation on Windows. It rewrites the arguments, so it runs after they are added.
            if (kind is not null) { WindowsCliLaunch.Configure(process.StartInfo, kind, binary == kind); }

            process.Start();
            started = true;
            process.StandardInput.Close();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(timeout);
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            var output = outputTask.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            var error = errorTask.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            return (process.ExitCode, output, error);
        }
        catch when (started && !process.HasExited)
        {
            try { OwnedProcessTermination.Kill(process); }
            catch (Exception killError) when (killError is not OutOfMemoryException) { }
            throw;
        }
    }

    /// <summary>
    /// The rows under the table header of <c>pi --list-models</c>, or null when the output is neither that table
    /// nor Pi's "No models available." answer. A row that does not fit the columns makes the whole output unreadable,
    /// so that an error text never reads as a model or as an empty list.
    /// </summary>
    static string[]? ParsePi(string output)
    {
        string[] text = [.. output.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)];
        string[][] lines = [.. text.Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))];
        var header = Array.FindIndex(lines, parts => parts is ["provider", "model", "context", ..]);
        if (header < 0)
        {
            // The login help after the first line is two paths of Pi's own documentation.
            var none = text is ["No models available."]
                || text is [var first, .. var help]
                    && first.StartsWith("No models available. Use /login to log into a provider", StringComparison.Ordinal)
                    && help.All(line => line.EndsWith(".md", StringComparison.Ordinal));
            return none ? [] : null;
        }
        var rows = lines[(header + 1)..];
        if (!rows.All(parts => parts.Length == lines[header].Length && IsTokenCount(parts[2]))) { return null; }
        // provider/model, so the same model id from two providers stays distinct and launches as listed.
        return [.. rows.Select(parts => parts[0] + "/" + parts[1])];
    }

    /// <summary>A context size as Pi prints it, for example <c>8192</c>, <c>200K</c> or <c>1.5M</c>.</summary>
    static bool IsTokenCount(string value) =>
        double.TryParse(value.TrimEnd('K', 'M'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _);

    /// <summary>Listed API models from <c>codex debug models</c>, with each model's reasoning levels when it reports them.</summary>
    internal static IReadOnlyCollection<string> ParseCodex(string output)
    {
        using var document = JsonDocument.Parse(output);
        var models = new List<string>();
        var efforts = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var item in document.RootElement.GetProperty("models").EnumerateArray())
        {
            if (!(item.TryGetProperty("supported_in_api", out var supported) && supported.ValueKind == JsonValueKind.True
                && item.TryGetProperty("visibility", out var visibility) && visibility.GetString() == "list"
                && item.TryGetProperty("slug", out var slug) && slug.GetString() is { Length: > 0 } name))
            {
                continue;
            }

            models.Add(name);
            if (item.TryGetProperty("supported_reasoning_levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
            {
                string[] known = [.. levels.EnumerateArray()
                    .Select(level => level.ValueKind == JsonValueKind.Object && level.TryGetProperty("effort", out var effort) ? effort.GetString() : null)
                    .OfType<string>().Where(effort => effort.Length > 0)];
                if (known.Length > 0) { efforts[name] = known; }
            }
        }
        return new DiscoveredModelCollection(models, efforts);
    }
}

public sealed record ModelCatalogStatus(string State, string Message);

public sealed record ModelCatalogSnapshot(IReadOnlyCollection<string> Models, ModelCatalogStatus? Status);

/// <summary>An empty model list, with the short fixed reason that a caller may see.</summary>
public sealed class UnreadableModelCollection(string reason) : IReadOnlyCollection<string>
{
    public const string NotStarted = "not found or not started";
    public const string NoAnswer = "no answer in time";
    public const string ExitedWithError = "exited with an error";
    public const string Unreadable = "unreadable output";
    public const string NoModels = "no models listed";

    public string Reason => reason;

    public int Count => 0;

    public IEnumerator<string> GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A discovered model list; also knows each model's reasoning levels when the CLI reports them.</summary>
public sealed class DiscoveredModelCollection(IReadOnlyList<string> models, IReadOnlyDictionary<string, IReadOnlyList<string>> efforts) : IReadOnlyCollection<string>
{
    public int Count => models.Count;

    /// <summary>The model's reported levels, or null when the CLI did not report any.</summary>
    public IReadOnlyList<string>? EffortsFor(string model) => efforts.GetValueOrDefault(model);

    public IEnumerator<string> GetEnumerator() => models.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
