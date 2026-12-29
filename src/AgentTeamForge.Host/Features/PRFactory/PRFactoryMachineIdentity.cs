using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTeamForge.Host.Hosting;

namespace AgentTeamForge.Host.Features.PRFactory;

internal sealed record PRFactoryMachine(string? Fingerprint);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PRFactoryMachine))]
internal sealed partial class PRFactoryMachineJson : JsonSerializerContext;

/// <summary>
/// The fingerprint that PRFactory knows this state directory by. It is made once and then never replaced or deleted:
/// another value is another machine, and the pins stay on the old one.
/// </summary>
public static class PRFactoryMachineIdentity
{
    const string Name = "prfactory-machine.json";
    const string Unusable = "prfactory_identity_unusable";
    const string Unsaved = "prfactory_identity_unsaved";

    /// <summary>The saved fingerprint, or null when none is saved. Throws when a saved one cannot be used.</summary>
    public static string? Read(StateDirectory state)
    {
        var path = Path.Combine(state.Path, Name);
        try
        {
            var value = JsonSerializer.Deserialize(StateDirectory.ReadPrivateFile(path), PRFactoryMachineJson.Default.PRFactoryMachine)?.Fingerprint;
            // A GUID, or the "host:user" text that an upgraded installation sent before.
            return value is not null && (Guid.TryParseExact(value, "D", out _) || value.Contains(':'))
                ? value : throw Damaged(path, $"{path} has no valid fingerprint");
        }
        catch (StateDirectoryException ex) when (ex.Code == "private_file_missing") { return null; }
        catch (StateDirectoryException ex) when (ex.Code != Unusable) { throw Damaged(path, ex.Message); }
        catch (JsonException) { throw Damaged(path, $"{path} is not valid JSON"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Damaged(path, $"cannot read {path}: {ex.Message}"); }
    }

    /// <summary>
    /// The saved fingerprint; saves one first when there is none. A saved connection without one was made by an older
    /// version, which sent "host:user", so that text becomes the identity. Call it before a connection is saved.
    /// </summary>
    public static string Ensure(StateDirectory state, string? machineName = null)
    {
        if (Read(state) is { } saved) { return saved; }
        var value = PRFactoryConnection.HasSettings(state)
            ? $"{machineName ?? Environment.MachineName}:{Environment.UserName}"
            : Guid.NewGuid().ToString("D");
        var path = Path.Combine(state.Path, Name);
        try
        {
            PRFactoryConnection.WritePrivate(path,
                JsonSerializer.SerializeToUtf8Bytes(new PRFactoryMachine(value), PRFactoryMachineJson.Default.PRFactoryMachine), overwrite: false);
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StateDirectoryException)
        {
            // The daemon and a command can save at the same time; the first one wins.
            return Read(state) ?? throw new StateDirectoryException(Unsaved,
                $"cannot save {path}: {ex.Message}. Make the state directory writable for this user.");
        }
    }

    static StateDirectoryException Damaged(string path, string reason) => new(Unusable,
        $"{reason}. Restore {path} from a backup, or correct its permissions if ATF cannot read it. "
        + $"Only if that is not possible: run atf prfactory disconnect, delete {path}, and connect again. "
        + "That makes a new machine in PRFactory, and the pins stay on the old machine. ATF never deletes or replaces the file.");
}
