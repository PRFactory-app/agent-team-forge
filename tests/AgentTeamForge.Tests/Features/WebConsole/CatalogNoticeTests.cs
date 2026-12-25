using System.Text.Json;
using System.Text.Json.Nodes;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.Host.Features.WebConsole;
using AgentTeamForge.Host.Transport;
using AgentTeamForge.Tests.Support;
using Jint;

namespace AgentTeamForge.Tests.Features.WebConsole;

/// <summary>Statuses from real Pi reads, sent through the wire format into the Settings notice.</summary>
public sealed class CatalogNoticeTests
{
    [Fact]
    public async Task Settings_notice_shows_each_failure_reason_as_plain_text()
    {
        if (OperatingSystem.IsWindows()) { return; }
        using var dir = new TempStateDir();
        var noisy = dir.File("noisy.err");
        File.WriteAllText(noisy, "\u001b[31m<b>x</b>\u001b[0m " + new string('y', 900));

        var start = await Notice(dir, null);
        var limit = await Notice(dir, "exec sleep 20");
        var exit = await Notice(dir, $"cat '{noisy}' >&2\nexit 3");
        var silent = await Notice(dir, "exit 3");
        var unreadable = await Notice(dir, "echo unexpected");

        var all = new[] { start, limit, exit, silent, unreadable };
        Assert.All(all, notice => Assert.True((bool)notice!["failed"]!));
        var texts = all.Select(notice => (string)notice!["text"]!).ToArray();
        Assert.Equal(texts.Length, texts.Distinct().Count());
        Assert.StartsWith("Pi could not be started: ", texts[0], StringComparison.Ordinal);
        Assert.Equal("Pi did not answer within 1 seconds.", texts[1]);
        const string prefix = "Pi ended with an error (exit code 3): ";
        Assert.StartsWith(prefix + "<b>x</b> y", texts[2], StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', texts[2]);
        Assert.Equal(500, texts[2].Length - prefix.Length);
        Assert.Equal("Pi ended with an error (exit code 3)", texts[3]);
        Assert.Equal("Pi answered, but ATF could not read its model list.", texts[4]);

        foreach (var state in new[] { "reading", "empty" })
        {
            var notice = Eval($$"""{"state":"{{state}}","message":"m"}""");
            Assert.Equal(("m", false), ((string)notice!["text"]!, (bool)notice["failed"]!));
        }
        Assert.Null(Eval("null"));
    }

    static async Task<JsonNode?> Notice(TempStateDir dir, string? body)
    {
        var script = dir.File("pi-" + Guid.NewGuid().ToString("N")[..6]);
        if (body is not null)
        {
            File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var discovery = new BackendModelDiscovery(TimeSpan.FromSeconds(20), _ => script, piTimeout: TimeSpan.FromSeconds(1));
        await discovery.Warm(["pi"]);
        var response = new IpcResponse(true) { ModelCatalogStatus = new Dictionary<string, ModelCatalogStatus> { ["pi"] = discovery.Snapshot("pi").Status! } };
        var wire = JsonNode.Parse(JsonSerializer.Serialize(response, IpcJson.Default.IpcResponse))!;
        return Eval(wire["model_catalog_status"]!["pi"]!.ToJsonString());
    }

    static JsonNode? Eval(string status)
    {
        using var stream = typeof(WebConsoleServer).Assembly.GetManifestResourceStream("WebConsole.lib.js")!;
        using var reader = new StreamReader(stream);
        var engine = new Engine(o => o.TimeoutInterval(TimeSpan.FromSeconds(10)));
        engine.Execute(reader.ReadToEnd());
        engine.SetValue("raw", status);
        return JsonNode.Parse(engine.Evaluate("JSON.stringify(AtfLib.catalogNotice(JSON.parse(raw)))").AsString());
    }
}
