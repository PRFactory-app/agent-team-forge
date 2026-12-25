using System.Diagnostics;
using AgentTeamForge.Business.Features.Agents.Backends;
using AgentTeamForge.Business.Features.Processes;
using AgentTeamForge.Business.Features.Wake;
using System.Text.Json;

namespace AgentTeamForge.Business.Features.Jobs;

/// <summary>
/// Bounded, single-flight CLI catalog lookup per backend. A catalog is reused
/// for a few minutes so a CLI upgrade is noticed without a daemon restart; an
/// unknown (failed or empty) catalog is retried sooner.
/// </summary>
public sealed class BackendModelDiscovery
{
    static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    static readonly TimeSpan DefaultCatalogTtl = TimeSpan.FromMinutes(5);
    static readonly TimeSpan DefaultUnknownTtl = TimeSpan.FromMinutes(1);
    readonly Dictionary<string, (Lazy<IReadOnlyCollection<string>> Lookup, long Started)> _cache = [];
    readonly Dictionary<string, IReadOnlyCollection<string>> _known = [];
    readonly TimeSpan _timeout;
    readonly TimeSpan _catalogTtl;
    readonly TimeSpan _unknownTtl;
    readonly Func<string, string> _binary;
    readonly Action<string>? _log;

    public BackendModelDiscovery(Action<string>? log = null) : this(DefaultTimeout, backend => backend, log: log) { }

    internal BackendModelDiscovery(TimeSpan timeout, Func<string, string> binary, TimeSpan? catalogTtl = null, TimeSpan? unknownTtl = null,
        Action<string>? log = null)
    {
        _timeout = timeout;
        _binary = binary;
        _log = log;
        _catalogTtl = catalogTtl ?? DefaultCatalogTtl;
        _unknownTtl = unknownTtl ?? DefaultUnknownTtl;
    }

    public IReadOnlyCollection<string> GetModels(string backend)
    {
        // Not cached: a cached exception would not expire.
        if (backend == "antigravity") { return AntigravityModels(); }
        Lazy<IReadOnlyCollection<string>> lookup;
        lock (_cache)
        {
            if (!_cache.TryGetValue(backend, out var entry) || Expired(entry.Lookup, entry.Started))
            {
                entry = (new Lazy<IReadOnlyCollection<string>>(() =>
                {
                    var models = Discover(backend);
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

    public IReadOnlyCollection<string> CachedModels(string backend)
    {
        // The last completed lookup, so an in-flight refresh does not blank the catalog.
        lock (_cache) { return _known.GetValueOrDefault(backend) ?? []; }
    }

    /// <summary>Start catalog lookups in the background; a failure leaves that catalog unknown.</summary>
    public Task Warm(IEnumerable<string> backends) =>
        Task.WhenAll(backends.Where(backend => backend is "codex" or "pi" or "cursor").Distinct()
            .Select(backend => Task.Run(() => GetModels(backend))));

    bool Expired(Lazy<IReadOnlyCollection<string>> lookup, long started) =>
        lookup.IsValueCreated
        && TimeSpan.FromMilliseconds(Environment.TickCount64 - started) >= (lookup.Value.Count == 0 ? _unknownTtl : _catalogTtl);

    IReadOnlyCollection<string> Discover(string backend)
    {
        if (backend is not ("codex" or "pi" or "cursor"))
        {
            return [];
        }

        var name = backend == "cursor" ? "cursor-agent" : backend;
        try
        {
            var (exitCode, output, error) = RunCli(_binary(name),
                backend == "codex" ? ["debug", "models"] : ["--list-models"], name);
            if (exitCode != 0)
            {
                return Unreadable(backend, UnreadableModelCollection.ExitedWithError, $" (exit code {exitCode})",
                    // Some CLIs print a sign-in error to stdout only.
                    string.IsNullOrWhiteSpace(error) ? output : error);
            }

            IReadOnlyCollection<string> models;
            if (backend == "pi")
            {
                if (ParsePi(output) is not { } listed)
                {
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
            return Unreadable(backend, reason, "", ex.Message);
        }
    }

    /// <summary>Logs why a list cannot be read. Only the log gets the CLI's own text; the caller sees the fixed reason.</summary>
    UnreadableModelCollection Unreadable(string backend, string reason, string exit, string detail)
    {
        // A logger that throws would be cached by the Lazy in GetModels and never expire.
        try
        {
            _log?.Invoke($"model catalog: {backend} could not be read: {reason}{exit}"
                + (string.IsNullOrWhiteSpace(detail) ? "" : ": " + CodexQueueWake.SafeTail(detail)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return new UnreadableModelCollection(reason);
    }

    /// <summary>The slugs of <c>agy models</c>. A failed or empty lookup throws with the CLI's own text, which the caller shows.</summary>
    string[] AntigravityModels()
    {
        (int ExitCode, string Output, string Error) lookup;
        try { lookup = RunCli(ToolExecutable.Resolve(_binary("agy")), ["models"]); }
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
    (int ExitCode, string Output, string Error) RunCli(string binary, IEnumerable<string> args, string? kind = null)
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
            using var deadline = new CancellationTokenSource(_timeout);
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
    /// nor one of Pi's empty answers. Without the header, any two words would read as a model.
    /// </summary>
    static string[]? ParsePi(string output)
    {
        string[][] lines = [.. output.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length > 0)];
        var header = Array.FindIndex(lines, parts => parts is ["provider", "model", ..]);
        if (header < 0)
        {
            return lines is [] or [["No", "models", ..], ..] ? [] : null;
        }
        // provider/model, so the same model id from two providers stays distinct and launches as listed.
        return [.. lines.Skip(header + 1).Where(parts => parts.Length > 1).Select(parts => parts[0] + "/" + parts[1])];
    }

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
