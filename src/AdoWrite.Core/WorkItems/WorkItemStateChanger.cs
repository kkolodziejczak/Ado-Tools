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
/// Moves a work item to another state. The state is matched to one of its type's states, so a typo is
/// refused before anything is sent. An item already in that state is left alone. The change is sent with
/// a test of the revision it was read at, and, from the approval window, of the revision the person saw,
/// so an item someone edited meanwhile is never overwritten. The process decides which moves it allows;
/// a dry run lets Azure DevOps check the move without saving it.
/// </summary>
internal sealed class WorkItemStateChanger(IWorkItemEditClient client, IPeopleDirectory people, Uri organizationUrl)
{
    public async Task<UpdatedWorkItemDocument> ChangeAsync(
        int id,
        string state,
        string? reason,
        int? approvedRevision,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        WorkItem item = await AzureDevOpsCall.RunAsync(
            () => client.GetWorkItemAsync(id, cancellationToken),
            cancellationToken,
            WriteException.NotFound("workItemNotFound", $"Work item {id} was not found or the token cannot read it."));
        string project = Field(item, "System.TeamProject");
        string type = Field(item, "System.WorkItemType");
        string current = Field(item, "System.State");
        int revision = item.Rev ?? throw new WriteException("azureDevOps", "workItemNotFound", $"Azure DevOps did not say work item {id}'s revision.", ExitCodes.Error);
        string target = await StateOfTypeAsync(project, type, state, cancellationToken);
        Person author = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        UpdatedWorkItemDocument Document(string outcome, int shownRevision) =>
            new(outcome, id, type, Field(item, "System.Title"), current, target, reason, shownRevision, WorkItemLinks.Browser(organizationUrl, project, id), author.DisplayName);

        if (string.Equals(current, target, StringComparison.Ordinal))
        {
            return Document(WorkItemOutcomes.Unchanged, revision);
        }

        if (approvedRevision is { } approved && approved != revision)
        {
            throw Changed(id);
        }

        var patch = new JsonPatchDocument
        {
            new JsonPatchOperation { Operation = Operation.Test, Path = "/rev", Value = revision },
            new JsonPatchOperation { Operation = Operation.Add, Path = "/fields/System.State", Value = target }
        };
        if (reason is not null)
        {
            patch.Add(new JsonPatchOperation { Operation = Operation.Add, Path = "/fields/System.Reason", Value = reason });
        }

        WorkItem saved;
        try
        {
            saved = await WorkItemCreator.SaveAsync(() => client.UpdateAsync(id, patch, dryRun, cancellationToken), cancellationToken);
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

        return dryRun ? Document(WorkItemOutcomes.Preview, revision) : Document(WorkItemOutcomes.Updated, saved.Rev ?? revision + 1);
    }

    /// <summary>The type's own spelling of <paramref name="state"/>, matched without regard to case.</summary>
    private async Task<string> StateOfTypeAsync(string project, string type, string state, CancellationToken cancellationToken)
    {
        WorkItemType definition = await AzureDevOpsCall.RunAsync(() => client.GetTypeAsync(project, type, cancellationToken), cancellationToken);
        string[] states = [.. (definition.States ?? []).Select(known => known.Name).OfType<string>()];
        return states.FirstOrDefault(known => string.Equals(known, state, StringComparison.OrdinalIgnoreCase))
            ?? throw WriteException.Rejected("stateNotFound", $"Type {type} has no state '{state}'. Its states are: {string.Join(", ", states)}.");
    }

    private static WriteException Changed(int id) =>
        new(
            "azureDevOps",
            "workItemChanged",
            $"Work item {id} changed after it was read, so nothing was sent. Read it again and run the command again if the change still applies.",
            ExitCodes.Error);

    private static string Field(WorkItem item, string field) => WorkItemCreator.FieldText(item, field) ?? string.Empty;
}
