using System.Text.Json;
using System.Text.RegularExpressions;
using AgentTeamForge.Business.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

internal static partial class PRFactoryArtefacts
{
    // Below PRFactory's default request body limit; the whole request is frozen in SQLite.
    internal const long MaxUploadBytes = 20 * 1024 * 1024;

    public static async Task<List<PRFactoryArtefactFile>> CollectAsync(PRFactoryWorkItem item, string cwd, string? resultText, CancellationToken ct,
        IReadOnlyList<(Guid Id, string Name, string Path, string? BaseSha, string? BaseBranch)>? planRepositories = null,
        string? baseSha = null, string? baseBranch = null)
    {
        if (IsEpicMockup(item))
        {
            // PRFactory reads this HTML from the completion; an upload would replace the Discovery mockup.
            _ = MockupHtml(resultText) ?? throw new InvalidDataException(NoHtml);
            return [];
        }
        var files = new List<PRFactoryArtefactFile>();
        long total = 0;
        if (item.Type == "CustomStep" && string.IsNullOrWhiteSpace(item.ExpectedOutput))
        { throw new InvalidDataException("CustomStep is missing ExpectedOutput in the claim"); }
        if (!string.IsNullOrWhiteSpace(item.TicketArtefactFolder))
        {
            var folder = SafePath(cwd, item.TicketArtefactFolder);
            if (item.ExpectedOutput is { Length: > 0 } output)
            {
                if (Path.GetFileName(output) != output) { throw new InvalidDataException("ExpectedOutput must be a filename"); }
                SafePath(cwd, Path.Combine(item.TicketArtefactFolder, output));
            }
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
                {
                    if (item.Type == "CustomStep" && !string.Equals(Path.GetFileName(file), item.ExpectedOutput, StringComparison.OrdinalIgnoreCase)) { continue; }
                    var extension = Path.GetExtension(file).ToLowerInvariant();
                    if (extension is not (".md" or ".html") && !(item.Type == "Decomposition" && extension == ".json")
                        && Path.GetFileName(file) != item.ExpectedOutput) { continue; }
                    SafePath(cwd, Path.GetRelativePath(cwd, file));
                    if ((total += new FileInfo(file).Length) > MaxUploadBytes)
                    { throw new InvalidDataException($"artefacts exceed {MaxUploadBytes / (1024 * 1024)} MB at {Path.GetFileName(file)}"); }
                    files.Add(new(Path.GetFileName(file), await File.ReadAllTextAsync(file, ct), Kind(Path.GetFileName(file), item.Type)));
                }
            }
        }
        // PRFactory's built-in Phase 0 draft prompt asks for JSON on stdout rather than files.
        // Materialize that contract into the same artefacts as its local worker so the normal
        // upload and checkpoint validation still apply. A PRD that the agent wrote as a file wins.
        // The questions of the JSON win over a file: only the JSON is sure to have the options.
        string? resultError = null;
        if (item.Type == "TicketRefinement" && IsPrdDraft(item)
            && TryPrdResult(resultText, out var prd, out var questions, out resultError))
        {
            if (!files.Any(f => f.Kind == "prd")) { files.Add(new("prd.md", prd, "prd")); }
            if (questions.Count > 0)
            {
                files.RemoveAll(f => f.Kind == "qa-po");
                files.Add(new("qa.md", EscapedTextMarker + "\n# Product-owner questions\n\n" + string.Join("\n\n", questions) + "\n", "qa-po"));
            }
        }
        var required = RequiredKinds(item);
        // The Discovery prompts ask for the document in the final message, not for a file.
        if (DiscoveryFile(item) is { } discoveryFile && !string.IsNullOrWhiteSpace(resultText)
            && !files.Any(f => required.Contains(f.Kind, StringComparer.OrdinalIgnoreCase)))
        {
            var content = discoveryFile == "mockup.html" ? MockupHtml(resultText) : resultText;
            if (content is null) { resultError = NoHtml; }
            else { files.Add(new(discoveryFile, content, Kind(discoveryFile, item.Type))); }
        }
        if (required.Length > 0 && !files.Any(f => required.Contains(f.Kind, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"{item.Type} requires {string.Join(" or ", required)} output in {item.TicketArtefactFolder}; found: {string.Join(", ", files.Select(f => f.FileName))}"
                + (resultError is null ? "" : $"; agent result: {resultError}"));
        }
        if (item.ExpectedOutput is { Length: > 0 } expected && !files.Any(f => string.Equals(f.FileName, expected, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"Missing required output {item.TicketArtefactFolder}/{expected}");
        }
        if (item.RepositoryId is { } repositoryId && item.Type == "Planning")
        {
            var selected = planRepositories ?? [(repositoryId, RepositoryName(item, cwd), cwd, baseSha, baseBranch)];
            var repositories = new List<PRFactoryPlanRepository>();
            foreach (var (id, name, path, planBase, planBranch) in selected)
            {
                // The plan basis is the base the plan was written against, not the lead's HEAD after
                // the finalize turn committed the plan documents on top of it.
                var head = planBase ?? JobWorktree.Head(path);
                var paths = await JobWorktree.TrackedPathsAsync(path, ct, planBase);
                if (head is null || paths is null)
                {
                    // Single-repository planning keeps its pre-multi-repo behaviour: no basis, no failure.
                    // A partial multi-repository basis would misstate coverage, so that case fails.
                    if (planRepositories is null) { break; }
                    throw new InvalidDataException($"Planning repository {name} has no committed basis.");
                }
                repositories.Add(new(id, name, planBase is null ? JobWorktree.Branch(path) : planBranch ?? JobWorktree.Branch(path), head, paths));
            }
            if (repositories.Count > 0)
            {
                files.Add(new("plan-basis.json", JsonSerializer.Serialize(new PRFactoryPlanBasis(repositories),
                    PRFactoryWorkItemJson.Default.PRFactoryPlanBasis), "plan-basis"));
            }
        }
        return files;
    }

    // PRFactory removes the escape of the question text only from a document that starts with this line
    // (QaMarkdownParser.EscapedTextMarker). A qa.md that the agent wrote has no marker.
    const string EscapedTextMarker = "<!-- prfactory:escaped-question-text -->";

    const string NoHtml = "no HTML in the final message";

    static bool IsPrdDraft(PRFactoryWorkItem item) => ContextValue(item, "phase") == "prd";

    internal static bool IsEpicMockup(PRFactoryWorkItem item) => item.Type == "Discovery" && ContextValue(item, "phase") == "epic-mockup";

    /// <summary>The HTML of a mockup reply: the fenced html block that the prompt asks for, or else a bare HTML document.</summary>
    internal static string? MockupHtml(string? resultText)
    {
        var text = resultText ?? "";
        var html = HtmlFence().Match(text) is { Success: true } fence ? fence.Groups[1].Value : HtmlDocument().Match(text).Value;
        return html.Contains('<') ? html : null;
    }

    static string? ContextValue(PRFactoryWorkItem item, string name)
    {
        try
        {
            using var context = JsonDocument.Parse(item.ContextJson ?? "{}");
            return context.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Reads the PRD and the questions of the agent's JSON. Each question is a complete section of PRFactory's qa.md.</summary>
    static bool TryPrdResult(string? resultText, out string prd, out List<string> questions, out string? error)
    {
        prd = string.Empty;
        questions = [];
        error = "no JSON object with a non-empty string prd_markdown";
        if (string.IsNullOrWhiteSpace(resultText)) { error = "empty"; return false; }
        // Agents wrap the object in a fence and add prose around it; try the strictest reading first.
        var text = resultText.Trim();
        var candidates = new List<string> { text };
        candidates.AddRange(Fence().Matches(text).Select(m => m.Groups[1].Value));
        if (text.IndexOf('{') is var open and >= 0 && text.LastIndexOf('}') is var close && close > open)
        { candidates.Add(text[open..(close + 1)]); }
        foreach (var candidate in candidates)
        {
            try
            {
                using var document = JsonDocument.Parse(candidate);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("prd_markdown", out var value)
                    || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                { continue; }
                var parsed = new List<string>();
                if (root.TryGetProperty("questions", out var array) && array.ValueKind == JsonValueKind.Array)
                {
                    foreach (var question in array.EnumerateArray())
                    {
                        var q = parsed.Count + 1;
                        if (question.ValueKind != JsonValueKind.Object
                            || !question.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String
                            || !question.TryGetProperty("category", out var c) || c.ValueKind != JsonValueKind.String)
                        { error = $"question {q} needs string text and category"; return false; }
                        // Keep each question inside PRFactory's "## Q<n> [<Category>]" / "**Answer:**" grammar.
                        var category = string.Join(' ', c.GetString()!.Split(['[', ']', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        // PRFactory removes the added backslash again (QaMarkdownParser.EscapeQuestionText has the same rule).
                        var body = QaControlLine().Replace(t.GetString()!.Trim().Replace("\r\n", "\n"), @"$1\$2");
                        if (category.Length == 0 || body.Length == 0) { error = $"question {q} has empty text or category"; return false; }
                        parsed.Add(QaSection(q, category, body, question));
                    }
                }
                prd = value.GetString()!;
                questions = parsed;
                error = null;
                return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    // PRFactory writes the same section for a PRD that arrives over MCP (CliWorkflowService.Prd.cs). An optional
    // field with an incorrect JSON type counts as absent; PRFactory shows the user what is missing.
    static string QaSection(int number, string category, string text, JsonElement question)
    {
        var type = string.Equals(OneLine(question, "type"), "engineering", StringComparison.OrdinalIgnoreCase) ? "engineering" : "business";
        var section = $"## Q{number} [{category}]\n\n{text}\n**Type:** {type}\n";
        if (OneLine(question, "proposed_default") is { Length: > 0 } proposed) { section += $"**Proposed default:** {proposed}\n"; }
        string[] options = question.TryGetProperty("options", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(OneLine).Where(o => o.Length > 0)]
            : [];
        if (options.Length > 0) { section += "**Options:**\n" + string.Concat(options.Select(o => $"- {o}\n")); }
        return section + "\n**Answer:**";
    }

    static string OneLine(JsonElement question, string name) => question.TryGetProperty(name, out var value) ? OneLine(value) : "";

    // A line break ends a value in qa.md.
    static string OneLine(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? string.Join(' ', value.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        : "";

    [GeneratedRegex(@"^```[^\n]*\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"^[ \t]*```+[ \t]*html\b[^\n]*\n(.*?)^[ \t]*```", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlFence();

    [GeneratedRegex(@"(<!doctype html|<html\b).*</html>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HtmlDocument();

    [GeneratedRegex(@"^([^\S\n]*)(\\*(?:##[^\S\n]*Q|\*\*(?:Answer|Type|Proposed default|Depends on|Options):\*\*))", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex QaControlLine();

    static string RepositoryName(PRFactoryWorkItem item, string cwd)
    {
        try
        {
            using var context = JsonDocument.Parse(item.ContextJson ?? "{}");
            return context.RootElement.GetProperty("repositories").GetProperty("primary").GetProperty("name").GetString() ?? Path.GetFileName(cwd);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return Path.GetFileName(cwd); }
    }

    internal static string SafePath(string cwd, string relative)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Contains(".."))
        { throw new InvalidDataException("artefact path is outside the mapped repository"); }
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        { throw new InvalidDataException("artefact path is outside the mapped repository"); }
        var current = root;
        foreach (var part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (new FileInfo(current).LinkTarget is not null)
            { throw new InvalidDataException($"artefact symlink is forbidden: {relative}"); }
        }
        return path;
    }

    internal static string Kind(string file, string? type)
    {
        if (type == "CustomStep") { return "custom-step"; }
        if (type == "Discovery" && file == "mockup.html") { return "discovery-mockup"; }
        var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        if (name is "qa" or "questions") { return type == "TicketRefinement" ? "qa-po" : "qa-dev"; }
        if (name.StartsWith("plan-review", StringComparison.Ordinal)) { return "plan-review"; }
        if (name.StartsWith("plan", StringComparison.Ordinal)) { return "plan"; }
        if (name.StartsWith("code-review", StringComparison.Ordinal)) { return "code-review"; }
        return name;
    }

    /// <summary>The file of a Discovery step; the names are PRFactory's DiscoveryStepCatalog.</summary>
    static string? DiscoveryFile(PRFactoryWorkItem item) => item.Type != "Discovery" ? null : ContextValue(item, "step") switch
    {
        "Intake" => "idea.md",
        "Research" => "research.md",
        "BusinessCase" => "business-case.md",
        "RequirementDefinition" => "ticket.md",
        "Mockup" => "mockup.html",
        "TechnicalRefinement" => "tech-refinement.md",
        _ => null
    };

    /// <summary>The step delivers a document; otherwise the final message of the lead is its result.</summary>
    internal static bool RequiresDocument(PRFactoryWorkItem item) =>
        RequiredKinds(item).Length > 0 || !string.IsNullOrWhiteSpace(item.ExpectedOutput) || IsEpicMockup(item);

    /// <summary>Puts the block in the required Markdown document that was written last; any other document stays unchanged.</summary>
    internal static List<PRFactoryArtefactFile> WithNotice(PRFactoryWorkItem item, List<PRFactoryArtefactFile> files, string? cwd, string notice)
    {
        var required = RequiredKinds(item);
        int Rank(PRFactoryArtefactFile file) =>
            Array.FindIndex(required, k => k.Equals(file.Kind, StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? at : required.Length;
        // A file that ATF made from the final message is not on disk with this content; it counts as written last.
        DateTime Written(PRFactoryArtefactFile file)
        {
            if (cwd is null || string.IsNullOrWhiteSpace(item.TicketArtefactFolder)) { return DateTime.MaxValue; }
            var path = Path.Combine(cwd, item.TicketArtefactFolder, file.FileName);
            return File.Exists(path) && File.ReadAllText(path) == file.Content ? File.GetLastWriteTimeUtc(path) : DateTime.MaxValue;
        }
        var chosen = files.Where(f => Rank(f) < required.Length || string.Equals(f.FileName, item.ExpectedOutput, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(Written).ThenBy(Rank).ThenBy(f => f.FileName, StringComparer.Ordinal).FirstOrDefault();
        if (chosen is not null && !IsMarkdown(chosen.FileName))
        {
            var stem = Path.GetFileNameWithoutExtension(chosen.FileName);
            chosen = files.FirstOrDefault(f => IsMarkdown(f.FileName)
                && Path.GetFileNameWithoutExtension(f.FileName).Equals(stem, StringComparison.OrdinalIgnoreCase));
        }
        return chosen is null ? files
            : [.. files.Select(f => f == chosen ? f with { Content = FailedMembersBlock.Insert(f.Content, notice) } : f)];

        static bool IsMarkdown(string name) => Path.GetExtension(name).Equals(".md", StringComparison.OrdinalIgnoreCase);
    }

    static string[] RequiredKinds(PRFactoryWorkItem item)
    {
        var (step, phase) = (ContextValue(item, "step"), ContextValue(item, "phase"));
        return item.Type switch
        {
            "TicketRefinement" when step == "classify" => ["classification"],
            "TicketRefinement" when phase == "prd" => ["prd", "qa-po"],
            "TicketRefinement" when phase == "refinement" => ["ticket"],
            "TicketRefinement" => ["ticket", "prd", "classification", "qa-po"],
            "ClarifyingQuestions" => ["qa-dev", "qa-po"],
            "Planning" => ["plan"],
            "PlanReview" => ["plan-review"],
            "TestPlan" => ["testplan"],
            "CodeReview" => ["code-review"],
            "VisualQa" => ["visual-qa"],
            "Decomposition" => ["decomposition-proposal"],
            "CustomStep" => ["custom-step"],
            "Discovery" => DiscoveryFile(item) is { } file ? [Kind(file, item.Type)]
                : ["idea", "research", "business-case", "ticket", "tech-refinement", "compliance-review"],
            _ => []
        };
    }
}

internal sealed record PRFactoryPlanBasis(List<PRFactoryPlanRepository> Repositories);
internal sealed record PRFactoryPlanRepository(Guid RepositoryId, string Name, string? Branch, string HeadSha, string[] Paths);
