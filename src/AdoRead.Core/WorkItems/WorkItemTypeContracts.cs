using System.Text.Json.Serialization;

namespace AdoRead.WorkItems;

/// <summary>
/// A work-item type a project can create, such as Bug, User Story or a custom Defect. <see cref="States"/>,
/// <see cref="Fields"/> and <see cref="Transitions"/> are the type's definition, returned with <c>--full</c>:
/// a transition maps a state to the states an item can move to from it, and the empty key holds the states
/// a new item may start in.
/// </summary>
public sealed record WorkItemTypeDocument(
    string Name,
    string? ReferenceName,
    string? Description,
    bool IsDisabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkItemStateDocument>? States = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkItemTypeFieldDocument>? Fields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, IReadOnlyList<string>>? Transitions = null)
{
    /// <summary>The entry without the definition, which is what a list shows by default.</summary>
    public WorkItemTypeDocument Short() => this with { States = null, Fields = null, Transitions = null };
}

/// <summary>A state and its category: Proposed, InProgress, Resolved, Completed or Removed.</summary>
public sealed record WorkItemStateDocument(string Name, string? Category);

public sealed record WorkItemTypeFieldDocument(string ReferenceName, string Name, bool AlwaysRequired);

public sealed record WorkItemTypeQuery(Uri OrganizationUrl, string Project, bool Full);
