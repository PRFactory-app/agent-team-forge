using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentTeamForge.Business.Features.Jobs;
using AgentTeamForge.DAL.Features.Jobs;

namespace AgentTeamForge.Host.Features.PRFactory;

/// <summary>What ATF uploaded for one phase. The claim and the payloads are Host types, so this part stays in Host.</summary>
internal static class PRFactoryUploads
{
    public static PhaseUploads Read(PRFactoryTeamStore teams, string server, Guid id)
    {
        var documents = new HashSet<(string, string)>();
        var attachments = new HashSet<(string, string)>();
        if (teams.Get(server, id) is not { } team) { return new(null, documents, attachments); }
        string? folder = null;
        var mockup = false;
        try
        {
            var claim = JsonSerializer.Deserialize(team.ClaimedJson, PRFactoryWorkItemJson.Default.PRFactoryWorkItem);
            folder = Folder(claim?.TicketArtefactFolder);
            mockup = claim?.ApprovedMockupVersion is not null;
            if (team.Uploaded && teams.ArtefactDelivery(server, id)?.Payload is { } payload
                && JsonSerializer.Deserialize(payload, PRFactoryWorkItemJson.Default.PRFactoryArtefactRequest) is { } request)
            {
                foreach (var file in request.Artefacts)
                {
                    // Also without the block about failed members, which ATF added: the file on disk does not have it.
                    foreach (var content in (string[])[file.Content, FailedMembersBlock.Remove(file.Content)])
                    {
                        documents.Add((file.FileName, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))));
                    }
                }
            }
        }
        catch (JsonException) { } // Without a readable record the files stay.
        foreach (var upload in teams.UploadedAttachments(server, id))
        {
            // The frozen multipart body; its fields come before the file, so the first match is the field.
            var body = Encoding.Latin1.GetString(upload.Payload);
            if (Field(body, "Kind") == "attachment" && Field(body, "FileName") is { } name && Field(body, "Sha256") is { } hash)
            {
                attachments.Add(("attachments/" + name, hash));
            }
        }
        return new(folder, documents, attachments, mockup);
    }

    static string? Folder(string? claimed)
    {
        var folder = claimed?.Replace('\\', '/').Trim('/');
        return string.IsNullOrWhiteSpace(folder) || Path.IsPathRooted(claimed!) || folder.Split('/').Any(p => p is "." or ".." or "") ? null : folder;
    }

    static string? Field(string body, string name)
    {
        var header = body.IndexOf("name=" + name + "\r\n", StringComparison.Ordinal);
        var start = header < 0 ? -1 : body.IndexOf("\r\n\r\n", header, StringComparison.Ordinal);
        var end = start < 0 ? -1 : body.IndexOf("\r\n--", start + 4, StringComparison.Ordinal);
        return end < 0 ? null : Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(body[(start + 4)..end]));
    }
}
