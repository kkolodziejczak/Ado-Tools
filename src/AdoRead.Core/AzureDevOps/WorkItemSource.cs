using System.Net;
using AdoRead.Output;
using AdoRead.WorkItems;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoRead.AzureDevOps;

public sealed class WorkItemSource(IWorkItemTrackingClient client) : IWorkItemSource
{
    /// <summary>What a list entry shows; no rich text is requested.</summary>
    private static readonly string[] ListFields =
    [
        "System.TeamProject",
        "System.WorkItemType",
        "System.Title",
        "System.State",
        "System.AssignedTo",
        "System.Tags",
        "System.AreaPath",
        "System.IterationPath",
        "System.ChangedDate"
    ];

    public async Task<IReadOnlyList<int>> QueryAsync(string wiql, string? project, CancellationToken cancellationToken)
    {
        WorkItemQueryResult result;
        try
        {
            result = await client.QueryByWiqlAsync(wiql, project, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (VssServiceException exception) when (IsRejectedQuery(exception))
        {
            // The service message can name fields and values from the query, so it is not passed on.
            throw new WorkItemSourceException(
                "invalidWiql",
                "Azure DevOps rejected the query. Check that the project, area paths and fields it names exist, and the syntax of a --wiql query.",
                transient: false,
                exception);
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            throw AdoReadExceptionTranslator.WorkItemFailure(exception);
        }

        if (result.QueryResultType != QueryResultType.WorkItem)
        {
            throw new WorkItemSourceException(
                "unsupportedWiql",
                "Only a flat query that selects FROM WorkItems is supported, not a link or tree query.",
                transient: false);
        }

        return (result.WorkItems ?? []).Select(reference => reference.Id).ToArray();
    }

    /// <summary>A bad query arrives as a 400, or as a service exception without an HTTP status.</summary>
    private static bool IsRejectedQuery(VssServiceException exception) =>
        exception is not VssServiceResponseException response || response.HttpStatusCode == HttpStatusCode.BadRequest;

    public async Task<IReadOnlyList<SourceWorkItem>> GetManyAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        try
        {
            IReadOnlyList<WorkItem> items = await client.GetWorkItemsAsync(ids, ListFields, cancellationToken);
            Dictionary<int, SourceWorkItem> byId = items
                .Select(MapWorkItem)
                .ToDictionary(item => item.Id);
            return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            throw AdoReadExceptionTranslator.WorkItemFailure(exception);
        }
    }

    public async Task<IReadOnlyList<WorkItemTypeDocument>> GetTypesAsync(string project, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<WorkItemType> types = await client.GetWorkItemTypesAsync(project, cancellationToken);
            return types
                .Where(type => !string.IsNullOrWhiteSpace(type.Name))
                .Select(MapType)
                .ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            throw AdoReadExceptionTranslator.WorkItemFailure(exception);
        }
    }

    private static WorkItemTypeDocument MapType(WorkItemType type) =>
        new(
            type.Name,
            type.ReferenceName,
            string.IsNullOrWhiteSpace(type.Description) ? null : type.Description,
            type.IsDisabled,
            (type.States ?? []).Select(state => new WorkItemStateDocument(state.Name, state.Category)).ToArray(),
            (type.FieldInstances ?? [])
                .Select(field => new WorkItemTypeFieldDocument(field.ReferenceName, field.Name, field.AlwaysRequired))
                .ToArray(),
            (type.Transitions ?? new Dictionary<string, WorkItemStateTransition[]>())
                .ToDictionary(
                    transition => transition.Key,
                    transition => (IReadOnlyList<string>)(transition.Value ?? []).Select(target => target.To).ToArray(),
                    StringComparer.Ordinal));

    public async Task<SourceWorkItem?> GetAsync(int id, CancellationToken cancellationToken)
    {
        try
        {
            WorkItem item;
            try
            {
                item = await client.GetWorkItemAsync(id, cancellationToken);
            }
            catch (VssServiceResponseException exception) when (exception.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            SourceWorkItem workItem = MapWorkItem(item);
            return workItem with { RichTextFields = await GetRichTextFieldsAsync(workItem.Fields, cancellationToken) };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            throw AdoReadExceptionTranslator.WorkItemFailure(exception);
        }
    }

    /// <summary>
    /// Field values do not say whether a field holds HTML, so the project's field definitions are
    /// read once per work item. Only fields present on this item are kept. The item itself has already
    /// been read, so when the definitions cannot be, its rich-text fields stay raw HTML rather than
    /// failing the read.
    /// </summary>
    private async Task<IReadOnlySet<string>> GetRichTextFieldsAsync(
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken)
    {
        if (!fields.TryGetValue("System.TeamProject", out object? value)
            || value is not string project
            || string.IsNullOrWhiteSpace(project))
        {
            return SourceWorkItem.NoRichTextFields;
        }

        IReadOnlyList<WorkItemField2> definitions;
        try
        {
            definitions = await client.GetFieldsAsync(project, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            return SourceWorkItem.NoRichTextFields;
        }

        return definitions
            .Where(field => field.Type is FieldType.Html or FieldType.History)
            .Select(field => field.ReferenceName)
            .OfType<string>()
            .Where(fields.ContainsKey)
            .ToHashSet(StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<WorkItemCommentDocument>> GetAllCommentsAsync(
        string project,
        int id,
        CancellationToken cancellationToken)
    {
        try
        {
            var comments = new List<WorkItemCommentDocument>();
            var seenTokens = new HashSet<string>(StringComparer.Ordinal);
            string? continuationToken = null;
            do
            {
                CommentList page = await client.GetCommentsAsync(
                    project,
                    id,
                    continuationToken,
                    cancellationToken);
                comments.AddRange((page.Comments ?? []).Select(MapComment));
                continuationToken = string.IsNullOrWhiteSpace(page.ContinuationToken)
                    ? null
                    : page.ContinuationToken;
                if (continuationToken is not null && !seenTokens.Add(continuationToken))
                {
                    throw new WorkItemSourceException(
                        "commentPaginationLoop",
                        "Azure DevOps repeated a work-item comment continuation token.",
                        transient: false);
                }
            }
            while (continuationToken is not null);

            return comments
                .OrderBy(comment => comment.Id)
                .ThenBy(comment => comment.Version)
                .ToArray();
        }
        catch (WorkItemSourceException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            throw AdoReadExceptionTranslator.WorkItemFailure(exception);
        }
    }

    public async Task<Stream> GetAttachmentContentAsync(
        string project,
        Guid attachmentId,
        string fileName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetAttachmentContentAsync(project, attachmentId, fileName, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception))
        {
            throw AdoReadExceptionTranslator.WorkItemFailure(exception);
        }
    }

    private static SourceWorkItem MapWorkItem(WorkItem item) =>
        new(
            item.Id ?? 0,
            item.Rev ?? 0,
            ToUri(item.Url),
            (item.Fields ?? new Dictionary<string, object>())
                .ToDictionary(pair => pair.Key, pair => MapFieldValue(pair.Value), StringComparer.Ordinal),
            (item.Relations ?? [])
                .Select(relation => new SourceWorkItemRelation(
                    relation.Rel,
                    ToUri(relation.Url),
                    (relation.Attributes ?? new Dictionary<string, object>())
                        .ToDictionary(pair => pair.Key, pair => MapFieldValue(pair.Value), StringComparer.Ordinal)))
                .ToArray());

    /// <summary>
    /// Maps everything Azure DevOps supplies. <see cref="WorkItemCommentDocument.PlainText"/> is
    /// derived from the raw text by <see cref="WorkItemMapper"/> and is left null here.
    /// </summary>
    private static WorkItemCommentDocument MapComment(Comment comment) =>
        new(
            comment.Id,
            comment.Version,
            comment.CreatedBy?.UniqueName,
            comment.ModifiedBy?.UniqueName,
            ToUtc(comment.CreatedDate),
            ToUtc(comment.ModifiedDate),
            comment.IsDeleted,
            comment.Format.ToString().ToLowerInvariant(),
            comment.Text,
            comment.RenderedText,
            PlainText: null,
            (comment.Mentions ?? [])
                .Select(mention => new CommentMentionDocument(
                    mention.ArtifactId,
                    mention.ArtifactType,
                    mention.TargetId,
                    ToUri(mention.Url)))
                .ToArray(),
            (comment.Reactions ?? [])
                .Select(reaction => new CommentReactionDocument(
                    reaction.Type.ToString().ToLowerInvariant(),
                    reaction.Count,
                    reaction.IsCurrentUserEngaged))
                .ToArray(),
            ToUri(comment.Url));

    private static object? MapFieldValue(object? value) => value switch
    {
        null => null,
        IdentityRef identity => MapIdentity(identity),
        _ => value
    };

    private static IdentityDocument? MapIdentity(IdentityRef? identity) => identity is null
        ? null
        : new IdentityDocument(
            identity.DisplayName,
            identity.Id,
            identity.UniqueName,
            identity.Descriptor,
            ToUri(identity.Url),
            ToUri(identity.ImageUrl));

    private static DateTimeOffset? ToUtc(DateTime value) => value == default
        ? null
        : new DateTimeOffset(value.ToUniversalTime());

    private static Uri? ToUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ? uri : null;
}
