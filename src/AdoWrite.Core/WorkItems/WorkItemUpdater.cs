using System.Globalization;
using System.Net;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.WebApi;
using Microsoft.VisualStudio.Services.WebApi.Patch;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace AdoWrite.WorkItems;

/// <summary>
/// What <c>work-item update</c> changes, already checked without Azure DevOps. Null leaves a field as it
/// is; <see cref="Assignee"/> <c>none</c> unassigns the item. <see cref="AddTags"/> and
/// <see cref="RemoveTags"/> change its tags, <see cref="Parent"/> replaces its parent, and each of
/// <see cref="PullRequests"/> is linked unless it already is.
/// </summary>
internal sealed record WorkItemChange(
    string? State,
    string? Reason,
    string? Title,
    string? Assignee,
    string? Area,
    string? Sprint,
    IReadOnlyList<string> AddTags,
    IReadOnlyList<string> RemoveTags,
    int? Parent,
    IReadOnlyList<int> PullRequests,
    IReadOnlyList<KeyValuePair<string, string>> Fields)
{
    public const string Unassigned = "none";
}

/// <summary>
/// Changes a work item's state and fields, links and tags in one revision. Each value is checked against
/// the item's type before anything is sent, and only what differs from the item is sent, so an item that
/// already looks as asked is left alone. The change carries a test of the revision it was read at, and,
/// from the approval window, of the revision the person saw, so an item someone edited meanwhile is never
/// overwritten. The process decides what it allows; a dry run lets Azure DevOps check without saving.
/// </summary>
internal sealed class WorkItemUpdater(IWorkItemEditClient client, IPeopleDirectory people, IPullRequestCommentClient pullRequests, Uri organizationUrl)
{
    private const string ParentLink = "System.LinkTypes.Hierarchy-Reverse";

    private readonly WorkItemCreator _resolver = new(client, people, pullRequests, organizationUrl, TimeProvider.System);

    public async Task<UpdatedWorkItemDocument> UpdateAsync(int id, WorkItemChange change, int? approvedRevision, bool dryRun, CancellationToken cancellationToken)
    {
        WorkItem item = await AzureDevOpsCall.RunAsync(
            () => client.GetWorkItemAsync(id, cancellationToken),
            cancellationToken,
            WriteException.NotFound("workItemNotFound", $"Work item {id} was not found or the token cannot read it."));
        string project = Field(item, "System.TeamProject");
        string type = Field(item, "System.WorkItemType");
        string currentState = Field(item, "System.State");
        int revision = item.Rev ?? throw new WriteException("azureDevOps", "workItemNotFound", $"Azure DevOps did not say work item {id}'s revision.", ExitCodes.Error);
        WorkItemType definition = await AzureDevOpsCall.RunAsync(() => client.GetTypeAsync(project, type, cancellationToken), cancellationToken);
        Person author = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);

        var patch = new JsonPatchDocument { new JsonPatchOperation { Operation = Operation.Test, Path = "/rev", Value = revision } };
        var changes = new List<FieldChangeDocument>();
        // differs says whether the value changes when the shown text can't tell, such as two people with one name.
        void Set(string label, string field, string? before, string after, object value, bool? differs = null)
        {
            if (differs ?? !string.Equals(before ?? string.Empty, after, StringComparison.Ordinal))
            {
                patch.Add(new JsonPatchOperation { Operation = Operation.Add, Path = $"/fields/{field}", Value = value });
                changes.Add(new FieldChangeDocument(label, string.IsNullOrEmpty(before) ? null : before, after));
            }
        }

        string state = change.State is null ? currentState : StateOfType(definition, type, change.State);
        Set("State", "System.State", currentState, state, state);
        if (change.Reason is not null && !string.Equals(currentState, state, StringComparison.Ordinal))
        {
            Set("Reason", "System.Reason", Field(item, "System.Reason"), change.Reason, change.Reason);
        }

        if (change.Title is not null)
        {
            Set("Title", "System.Title", Field(item, "System.Title"), change.Title, change.Title);
        }

        await SetAssigneeAsync(change.Assignee, item, author, Set, cancellationToken);
        if (change.Area is not null)
        {
            // An area may be given with or without the project, which the stored path always starts with.
            string currentArea = Field(item, "System.AreaPath");
            string area = change.Area.Trim('\\');
            bool sameArea = string.Equals(currentArea, area, StringComparison.OrdinalIgnoreCase)
                || string.Equals(currentArea, $"{project}\\{area}", StringComparison.OrdinalIgnoreCase);
            Set("Area", "System.AreaPath", currentArea, change.Area, change.Area, differs: !sameArea);
        }

        if (change.Sprint is not null)
        {
            string iteration = await _resolver.ResolveSprintAsync(project, change.Sprint, cancellationToken);
            Set("Sprint", "System.IterationPath", Field(item, "System.IterationPath"), iteration, iteration);
        }

        if (change.AddTags.Count > 0 || change.RemoveTags.Count > 0)
        {
            string before = Field(item, "System.Tags");
            string after = Tags(before, change.AddTags, change.RemoveTags);
            Set("Tags", "System.Tags", before, after, after);
        }

        HashSet<string> typeFields = (definition.FieldInstances ?? []).Select(field => field.ReferenceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (FieldValue field in await _resolver.ConvertFieldsAsync(project, type, change.Fields, typeFields, author, cancellationToken))
        {
            int before = patch.Count;
            Set(field.ReferenceName, field.ReferenceName, Shown(item, field.ReferenceName), field.Shown, field.Value, differs: !SameValue(item, field.ReferenceName, field.Value));
            if (field.IsMarkdown && patch.Count > before)
            {
                WorkItemCreator.Markdown(patch, field.ReferenceName);
            }
        }

        if (change.Parent is { } parent)
        {
            await SetParentAsync(item, parent, patch, changes, cancellationToken);
        }

        await LinkPullRequestsAsync(item, change.PullRequests, patch, changes, cancellationToken);
        UpdatedWorkItemDocument Document(string outcome, int shownRevision) =>
            new(outcome, id, type, Field(item, "System.Title"), currentState, state, change.Reason, shownRevision, WorkItemLinks.Browser(organizationUrl, project, id), author.DisplayName)
            {
                Changes = changes
            };

        if (changes.Count == 0)
        {
            return Document(WorkItemOutcomes.Unchanged, revision);
        }

        if (approvedRevision is { } approved && approved != revision)
        {
            throw Changed(id);
        }

        WorkItem saved = await SaveAsync(id, revision, patch, dryRun, cancellationToken);
        return dryRun ? Document(WorkItemOutcomes.Preview, revision) : Document(WorkItemOutcomes.Updated, saved.Rev ?? revision + 1);
    }

    private async Task SetAssigneeAsync(
        string? assignee,
        WorkItem item,
        Person author,
        Action<string, string, string?, string, object, bool?> set,
        CancellationToken cancellationToken)
    {
        if (assignee is null)
        {
            return;
        }

        string? before = PersonName(item, "System.AssignedTo");
        if (string.Equals(assignee, WorkItemChange.Unassigned, StringComparison.OrdinalIgnoreCase))
        {
            if (before is not null)
            {
                set("Assigned to", "System.AssignedTo", before, "(nobody)", string.Empty, true);
            }

            return;
        }

        (MentionDocument person, string account) = await _resolver.ResolvePersonAsync(assignee, "assignee", author, cancellationToken);
        string after = person.DisplayName ?? person.Input;

        // Two people can share a name: then the window names the new one by how the agent named them.
        if (string.Equals(after, before, StringComparison.Ordinal))
        {
            after = $"{after} ({person.Input})";
        }
        if (!string.Equals(PersonAccount(item, "System.AssignedTo"), account, StringComparison.OrdinalIgnoreCase))
        {
            set("Assigned to", "System.AssignedTo", before, after, account, true);
        }
    }

    /// <summary>A new parent replaces the old one: its link is removed by position, which the revision test pins.</summary>
    private async Task SetParentAsync(WorkItem item, int parent, JsonPatchDocument patch, List<FieldChangeDocument> changes, CancellationToken cancellationToken)
    {
        IList<WorkItemRelation> relations = item.Relations ?? [];
        int index = relations.ToList().FindIndex(relation => relation.Rel == ParentLink);
        int? current = index < 0 ? null : IdOf(relations[index].Url);
        if (current == parent)
        {
            return;
        }

        Uri url = await _resolver.ParentUrlAsync(parent, cancellationToken);
        if (index >= 0)
        {
            patch.Add(new JsonPatchOperation { Operation = Operation.Remove, Path = $"/relations/{index}" });
        }

        patch.Add(new JsonPatchOperation { Operation = Operation.Add, Path = "/relations/-", Value = new WorkItemRelation { Rel = ParentLink, Url = url.AbsoluteUri } });
        changes.Add(new FieldChangeDocument("Parent", current is { } old ? $"work item {old}" : null, $"work item {parent}"));
    }

    private async Task LinkPullRequestsAsync(WorkItem item, IReadOnlyList<int> ids, JsonPatchDocument patch, List<FieldChangeDocument> changes, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return;
        }

        IReadOnlyList<string> links = await _resolver.PullRequestLinksAsync(ids, cancellationToken);
        HashSet<string> linked = (item.Relations ?? []).Select(relation => relation.Url).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((int id, string link) in ids.Zip(links))
        {
            if (linked.Contains(link))
            {
                continue;
            }

            patch.Add(new JsonPatchOperation
            {
                Operation = Operation.Add,
                Path = "/relations/-",
                Value = new WorkItemRelation { Rel = "ArtifactLink", Url = link, Attributes = new Dictionary<string, object> { ["name"] = "Pull Request" } }
            });
            changes.Add(new FieldChangeDocument("Pull request", null, $"PR {id.ToString(CultureInfo.InvariantCulture)} linked"));
        }
    }

    private async Task<WorkItem> SaveAsync(int id, int revision, JsonPatchDocument patch, bool dryRun, CancellationToken cancellationToken)
    {
        try
        {
            return await WorkItemCreator.SaveAsync(() => client.UpdateAsync(id, patch, dryRun, cancellationToken), cancellationToken);
        }
        catch (WriteException exception) when (exception.InnerException is VssServiceResponseException { HttpStatusCode: HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed })
        {
            throw Changed(id);
        }
        catch (WriteException exception) when (exception.Code == "workItemRefused")
        {
            // A failed revision test can come back as an ordinary refusal: a newer revision tells the two apart.
            WorkItem now = await AzureDevOpsCall.RunAsync(() => client.GetWorkItemAsync(id, cancellationToken), cancellationToken);
            throw now.Rev == revision ? exception : Changed(id);
        }
    }

    /// <summary>The type's own spelling of <paramref name="state"/>, matched without regard to case.</summary>
    private static string StateOfType(WorkItemType definition, string type, string state)
    {
        string[] states = [.. (definition.States ?? []).Select(known => known.Name).OfType<string>()];
        return states.FirstOrDefault(known => string.Equals(known, state, StringComparison.OrdinalIgnoreCase))
            ?? throw WriteException.Rejected("stateNotFound", $"Type {type} has no state '{state}'. Its states are: {string.Join(", ", states)}.");
    }

    /// <summary>The tags as Azure DevOps writes them, <c>a; b</c>, with the new ones added and the named ones taken out, ignoring case.</summary>
    private static string Tags(string current, IReadOnlyList<string> add, IReadOnlyList<string> remove)
    {
        List<string> tags = [.. current.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        tags.RemoveAll(tag => remove.Contains(tag, StringComparer.OrdinalIgnoreCase));
        tags.AddRange(add.Where(tag => !tags.Contains(tag, StringComparer.OrdinalIgnoreCase)));
        return string.Join("; ", tags);
    }

    private static int? IdOf(string? url) =>
        url is not null && int.TryParse(url[(url.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : null;

    private static string? PersonName(WorkItem item, string field) =>
        item.Fields?.TryGetValue(field, out object? value) == true
            ? value switch
            {
                IdentityRef person => person.DisplayName ?? person.UniqueName,
                null => null,
                _ => value.ToString()
            }
            : null;

    private static string? PersonAccount(WorkItem item, string field) =>
        item.Fields?.TryGetValue(field, out object? value) == true ? (value as IdentityRef)?.UniqueName ?? value?.ToString() : null;

    /// <summary>
    /// Whether the item's field already holds <paramref name="wanted"/>, compared by value: a person by account, a
    /// date as the same instant, a number by value, a boolean or GUID without regard to case (True, true), and
    /// any other text exactly: a change of case is a change the person asked for.
    /// </summary>
    private static bool SameValue(WorkItem item, string field, object wanted)
    {
        if (item.Fields?.TryGetValue(field, out object? current) != true || current is null)
        {
            return false;
        }

        string? text = Convert.ToString(wanted, CultureInfo.InvariantCulture);
        return current switch
        {
            IdentityRef person => string.Equals(person.UniqueName, text, StringComparison.OrdinalIgnoreCase),
            DateTime date => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime asked)
                && date.ToUniversalTime() == asked.ToUniversalTime(),
            int or long or double or float or decimal => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
                && Convert.ToDecimal(current, CultureInfo.InvariantCulture) == number,
            _ => string.Equals(
                Convert.ToString(current, CultureInfo.InvariantCulture),
                text,
                wanted is bool || Guid.TryParse(text, out _) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        };
    }

    /// <summary>A field's value as the window shows it: a person by name, anything else as text.</summary>
    private static string? Shown(WorkItem item, string field) => PersonName(item, field);

    private static WriteException Changed(int id) =>
        new(
            "azureDevOps",
            "workItemChanged",
            $"Work item {id} changed after it was read, so nothing was sent. Read it again and run the command again if the change still applies.",
            ExitCodes.Error);

    private static string Field(WorkItem item, string field) => WorkItemCreator.FieldText(item, field) ?? string.Empty;
}
