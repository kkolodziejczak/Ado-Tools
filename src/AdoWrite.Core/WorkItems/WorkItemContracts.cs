using System.Text.Json.Serialization;
using AdoWrite.Comments;

namespace AdoWrite.WorkItems;

public static class WorkItemKinds
{
    public const string WorkItemCreate = "workItemCreate";
    public const string WorkItemUpdate = "workItemUpdate";
}

internal static class WorkItemLinks
{
    /// <summary>Where the work item opens in the browser.</summary>
    public static Uri Browser(Uri organizationUrl, string project, int id) =>
        new(organizationUrl, $"{Uri.EscapeDataString(project)}/_workitems/edit/{id}");
}

public static class WorkItemOutcomes
{
    public const string Created = "created";
    public const string Updated = "updated";

    /// <summary>A work item of yours with the same key already exists and is returned as it is.</summary>
    public const string Existing = "existing";

    /// <summary>The work item is already in the asked state, so nothing was sent.</summary>
    public const string Unchanged = "unchanged";

    public const string Preview = "preview";
}

/// <summary>
/// The result of <c>work-item create</c>. <see cref="Outcome"/> is <c>created</c>, <c>existing</c> or
/// <c>preview</c>. <see cref="BodyField"/> is the field the body went to: Repro Steps when the type has
/// it, else Description. <see cref="Fields"/> are the <c>--field</c> values as sent. Only a preview
/// carries <see cref="Text"/>, the body as it would be saved.
/// </summary>
public sealed record CreatedWorkItemDocument(
    string Outcome,
    int? WorkItemId,
    string Type,
    string Title,
    string Project,
    string? AreaPath,
    string? IterationPath,
    string? State,
    MentionDocument? AssignedTo,
    IReadOnlyList<string> Tags,
    int? ParentId,
    IReadOnlyList<int> PullRequests,
    IReadOnlyDictionary<string, string> Fields,
    string BodyField,
    string Key,
    Uri? Url,
    string ActingAs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MarkerKept = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Notice = null);

/// <summary>
/// The result of <c>work-item update</c>. <see cref="Outcome"/> is <c>updated</c>, <c>unchanged</c> or
/// <c>preview</c>. <see cref="Revision"/> is the revision the change was checked against, or the new
/// one after an update. <see cref="Changes"/> lists each field, link or tag the update changes, with
/// its value before and after; an item that already looks as asked has none.
/// </summary>
public sealed record UpdatedWorkItemDocument(
    string Outcome,
    int WorkItemId,
    string Type,
    string Title,
    string PreviousState,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
    int Revision,
    Uri Url,
    string ActingAs)
{
    public IReadOnlyList<FieldChangeDocument> Changes { get; init; } = [];
}

/// <summary>One thing an update changes: <see cref="Field"/> is a label such as <c>State</c> or <c>Assigned to</c>, or a field's reference name; null means none.</summary>
public sealed record FieldChangeDocument(string Field, string? Before, string? After);
