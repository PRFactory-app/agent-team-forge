using System.Text.Json.Serialization;

namespace AgentTeamForge.Host.Features.Drain;

/// <summary>
/// One ticket or local job that keeps work on this machine. <c>Holds</c> is false for work that cannot end by itself; the
/// command does not wait for it.
/// </summary>
public sealed record DrainWork(string Kind, string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Name, string State, bool Holds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason = null)
{
    public const string Ticket = "ticket";
    public const string LocalJob = "local_job";
}

/// <summary>
/// <c>Phase</c> is waiting, handover or done. <c>Settled</c> is false while a connector tick runs that started with the
/// intake on.
/// </summary>
public sealed record DrainState(string Phase,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Run, bool Settled, IReadOnlyList<DrainWork> Work)
{
    public const string Waiting = "waiting";
    public const string Handover = "handover";
    public const string Done = "done";
}
