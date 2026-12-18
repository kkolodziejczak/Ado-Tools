using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace AdoWrite.AzureDevOps;

/// <summary>The calls <c>work-item create</c> and <c>work-item update</c> need.</summary>
public interface IWorkItemEditClient
{
    /// <summary>One work-item type of the project with its fields.</summary>
    Task<WorkItemType> GetTypeAsync(string project, string type, CancellationToken cancellationToken);

    /// <summary>Every field definition of the project: its type and whether it is read-only.</summary>
    Task<IReadOnlyList<WorkItemField2>> GetFieldsAsync(string project, CancellationToken cancellationToken);

    /// <summary>Every iteration path of the project, as a work item's Iteration Path field writes it.</summary>
    Task<IReadOnlyList<string>> GetIterationPathsAsync(string project, CancellationToken cancellationToken);

    /// <summary>The IDs a flat WIQL query matches in the project.</summary>
    Task<IReadOnlyList<int>> QueryAsync(string project, string wiql, CancellationToken cancellationToken);

    /// <summary>The named fields of each work item that still exists; deleted ones are left out.</summary>
    Task<IReadOnlyList<WorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken);

    /// <summary>One work item with every field and its revision.</summary>
    Task<WorkItem> GetWorkItemAsync(int id, CancellationToken cancellationToken);

    /// <summary>Creates a work item, or with <paramref name="validateOnly"/> only checks the process rules and saves nothing.</summary>
    Task<WorkItem> CreateAsync(string project, string type, JsonPatchDocument patch, bool validateOnly, CancellationToken cancellationToken);

    /// <summary>Changes a work item, or with <paramref name="validateOnly"/> only checks the process rules and saves nothing.</summary>
    Task<WorkItem> UpdateAsync(int id, JsonPatchDocument patch, bool validateOnly, CancellationToken cancellationToken);
}

public sealed class SdkWorkItemEditClient(WorkItemTrackingHttpClient client) : IWorkItemEditClient
{
    /// <summary>Deep enough for any iteration tree a team plans with.</summary>
    private const int IterationDepth = 14;

    public Task<WorkItemType> GetTypeAsync(string project, string type, CancellationToken cancellationToken) =>
        client.GetWorkItemTypeAsync(project, type, userState: null, cancellationToken);

    public async Task<IReadOnlyList<WorkItemField2>> GetFieldsAsync(string project, CancellationToken cancellationToken) =>
        await client.GetWorkItemFieldsAsync(project, expand: null, userState: null, cancellationToken);

    public async Task<IReadOnlyList<string>> GetIterationPathsAsync(string project, CancellationToken cancellationToken)
    {
        WorkItemClassificationNode root = await client.GetClassificationNodeAsync(
            project,
            TreeStructureGroup.Iterations,
            path: null,
            depth: IterationDepth,
            userState: null,
            cancellationToken);
        var paths = new List<string>();
        Collect(root, root.Name, paths);
        return paths;
    }

    /// <summary>The root node is named after the project, so the names down the tree form the field's path.</summary>
    private static void Collect(WorkItemClassificationNode node, string path, List<string> paths)
    {
        paths.Add(path);
        foreach (WorkItemClassificationNode child in node.Children ?? [])
        {
            Collect(child, $"{path}\\{child.Name}", paths);
        }
    }

    public async Task<IReadOnlyList<int>> QueryAsync(string project, string wiql, CancellationToken cancellationToken)
    {
        WorkItemQueryResult result = await client.QueryByWiqlAsync(new Wiql { Query = wiql }, project, timePrecision: null, top: null, userState: null, cancellationToken);
        return (result.WorkItems ?? []).Select(reference => reference.Id).ToArray();
    }

    /// <summary>Azure DevOps rejects batches larger than this.</summary>
    private const int WorkItemBatchSize = 200;

    public async Task<IReadOnlyList<WorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken)
    {
        var items = new List<WorkItem>(ids.Count);
        foreach (int[] batch in ids.Chunk(WorkItemBatchSize))
        {
            // An item deleted since the query comes back as null.
            items.AddRange((await client.GetWorkItemsAsync(
                batch,
                fields,
                asOf: null,
                expand: null,
                errorPolicy: WorkItemErrorPolicy.Omit,
                userState: null,
                cancellationToken)).OfType<WorkItem>());
        }

        return items;
    }

    public Task<WorkItem> GetWorkItemAsync(int id, CancellationToken cancellationToken) =>
        client.GetWorkItemAsync(id, fields: null, asOf: null, expand: WorkItemExpand.Relations, userState: null, cancellationToken);

    public Task<WorkItem> CreateAsync(string project, string type, JsonPatchDocument patch, bool validateOnly, CancellationToken cancellationToken) =>
        client.CreateWorkItemAsync(
            patch,
            project,
            type,
            validateOnly,
            bypassRules: null,
            suppressNotifications: null,
            expand: null,
            userState: null,
            cancellationToken);

    public Task<WorkItem> UpdateAsync(int id, JsonPatchDocument patch, bool validateOnly, CancellationToken cancellationToken) =>
        client.UpdateWorkItemAsync(
            patch,
            id,
            validateOnly,
            bypassRules: null,
            suppressNotifications: null,
            expand: null,
            userState: null,
            cancellationToken);
}
