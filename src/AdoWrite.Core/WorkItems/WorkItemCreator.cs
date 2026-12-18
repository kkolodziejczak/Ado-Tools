using System.Globalization;
using System.Net;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using Microsoft.VisualStudio.Services.WebApi.Patch;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace AdoWrite.WorkItems;

/// <summary>
/// What to create, already checked without Azure DevOps. <see cref="Fields"/> are the <c>--field</c>
/// values by reference name, none of them a field a dedicated option sets.
/// </summary>
internal sealed record WorkItemRequest(
    string Project,
    string Type,
    string Title,
    string? Body,
    string? Agent,
    string? Area,
    string? Sprint,
    string? Assignee,
    IReadOnlyList<string> Tags,
    int? Parent,
    IReadOnlyList<int> PullRequests,
    IReadOnlyList<KeyValuePair<string, string>> Fields,
    string? State,
    string? Key,
    bool DryRun)
{
    /// <summary>Azure DevOps keeps at most this many characters of a title.</summary>
    public const int MaxTitleLength = 255;
}

/// <summary>
/// Creates a work item of any type the project has. The body goes to Repro Steps when the type has it,
/// else to Description, in Markdown, and ends with the hidden marker of the write's key. An item of yours
/// with the same type, title and key is returned instead, so running the command again creates no second
/// one. A create that got no answer may still be saved after the search, so a run with the same key waits
/// for it (<see cref="UnansweredCreate"/>). A dry run lets Azure DevOps check the whole item against the
/// process rules and saves nothing.
/// </summary>
internal sealed class WorkItemCreator(
    IWorkItemEditClient client,
    IPeopleDirectory people,
    IPullRequestCommentClient pullRequests,
    Uri organizationUrl,
    TimeProvider clock)
{
    public const string ReproSteps = "Microsoft.VSTS.TCM.ReproSteps";
    public const string Description = "System.Description";

    private const string Title = "System.Title";

    public async Task<CreatedWorkItemDocument> CreateAsync(WorkItemRequest request, CancellationToken cancellationToken)
    {
        WorkItemType type = await AzureDevOpsCall.RunAsync(
            () => client.GetTypeAsync(request.Project, request.Type, cancellationToken),
            cancellationToken,
            WriteException.NotFound(
                "typeNotFound",
                $"Project {request.Project} has no work-item type '{request.Type}', or the project doesn't exist. List the types with 'ado-read work-item type list'."));
        HashSet<string> typeFields = (type.FieldInstances ?? [])
            .Select(field => field.ReferenceName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string bodyField = BodyFieldOf(type.Name, typeFields);
        Person author = await AzureDevOpsCall.RunAsync(() => people.GetSignedInUserAsync(cancellationToken), cancellationToken);
        string key = request.Key ?? KeyOf(request);
        string identity = UnansweredIdentity(type.Name, request.Title, key);

        // Runs with one key take turns, so two identical runs started together can't both miss the other's item.
        using IDisposable createLock = await PostLock.AcquireAsync(organizationUrl, $"work-item-create:{key}", cancellationToken);
        if (await FindExistingAsync(request, type.Name, bodyField, key, cancellationToken) is { } existing)
        {
            UnansweredCreate.Clear(organizationUrl, identity);
            return Existing(existing, request, type.Name, bodyField, key, author);
        }

        if (!request.DryRun)
        {
            RefuseWhileUnanswered(identity);
        }

        IReadOnlyList<FieldValue> fields = await ConvertFieldsAsync(request.Project, request.Type, request.Fields, typeFields, author, cancellationToken);
        string? iteration = request.Sprint is null ? null : await ResolveSprintAsync(request.Project, request.Sprint, cancellationToken);
        (MentionDocument Person, string Account)? assignee = request.Assignee is null
            ? null
            : await ResolvePersonAsync(request.Assignee, "assignee", author, cancellationToken);
        Uri? parent = request.Parent is { } parentId ? await ParentUrlAsync(parentId, cancellationToken) : null;
        IReadOnlyList<string> pullRequestLinks = await PullRequestLinksAsync(request.PullRequests, cancellationToken);
        string body = Compose(request, author, key);
        JsonPatchDocument patch = Patch(request, bodyField, body, iteration, assignee?.Account, fields, parent, pullRequestLinks);
        bool dryRun = request.DryRun;
        WorkItem saved = dryRun
            ? await SaveAsync(() => client.CreateAsync(request.Project, type.Name, patch, validateOnly: true, cancellationToken), cancellationToken)
            : await SaveAnsweredAsync(() => client.CreateAsync(request.Project, type.Name, patch, validateOnly: false, cancellationToken), identity, cancellationToken);
        return new CreatedWorkItemDocument(
            dryRun ? WorkItemOutcomes.Preview : WorkItemOutcomes.Created,
            dryRun ? null : saved.Id,
            type.Name,
            request.Title,
            request.Project,
            request.Area,
            iteration,
            request.State,
            assignee?.Person,
            request.Tags,
            request.Parent,
            request.PullRequests,
            fields.ToDictionary(field => field.ReferenceName, field => field.Shown, StringComparer.Ordinal),
            bodyField,
            key,
            dryRun || saved.Id is not { } id ? null : WorkItemLinks.Browser(organizationUrl, request.Project, id),
            author.DisplayName,
            MarkerKept: dryRun ? null : CommentMarker.Marks(FieldText(saved, bodyField), key),
            Text: dryRun ? body : null);
    }

    /// <summary>
    /// Bugs describe themselves in Repro Steps, which the default forms show instead of Description; a
    /// custom type is treated the same way when it has that field.
    /// </summary>
    private static string BodyFieldOf(string type, HashSet<string> typeFields) =>
        typeFields.Contains(ReproSteps) ? ReproSteps
        : typeFields.Contains(Description) ? Description
        : throw WriteException.Rejected(
            "bodyFieldUnavailable",
            $"Type {type} has neither Repro Steps nor Description, so its body and duplicate marker have nowhere to go.");

    /// <summary>Everything the item is created with except the agent footer, so a retry that only changes --agent finds it.</summary>
    private static string KeyOf(WorkItemRequest request) =>
        CommentMarker.Hash(
        [
            "workItem",
            request.Project.ToLowerInvariant(),
            request.Type.ToLowerInvariant(),
            request.Title,
            request.Body ?? string.Empty,
            request.Area ?? string.Empty,
            request.Sprint ?? string.Empty,
            request.Assignee?.ToLowerInvariant() ?? string.Empty,
            string.Join(';', request.Tags.Order(StringComparer.OrdinalIgnoreCase)),
            request.Parent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            string.Join(',', request.PullRequests.Order()),
            string.Join('\n', request.Fields.Select(field => $"{field.Key}={field.Value}").Order(StringComparer.Ordinal)),
            request.State ?? string.Empty
        ]);

    private static readonly string[] ExistingFields = [Title, "System.State", "System.AreaPath", "System.IterationPath"];

    /// <summary>
    /// Items you created with this type and title, whose body carries the key's marker. Only your own count,
    /// so someone quoting the marker never stands in for the item.
    /// </summary>
    private async Task<WorkItem?> FindExistingAsync(WorkItemRequest request, string type, string bodyField, string key, CancellationToken cancellationToken)
    {
        string wiql = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project"
            + $" AND [System.WorkItemType] = '{Quote(type)}' AND [System.Title] = '{Quote(request.Title)}'"
            + " AND [System.CreatedBy] = @Me ORDER BY [System.Id]";
        IReadOnlyList<int> ids = await AzureDevOpsCall.RunAsync(() => client.QueryAsync(request.Project, wiql, cancellationToken), cancellationToken);
        if (ids.Count == 0)
        {
            return null;
        }

        IReadOnlyList<WorkItem> items = await AzureDevOpsCall.RunAsync(
            () => client.GetWorkItemsAsync(ids, [.. ExistingFields, bodyField], cancellationToken),
            cancellationToken);
        return items.FirstOrDefault(item => CommentMarker.Marks(FieldText(item, bodyField), key));
    }

    private static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private CreatedWorkItemDocument Existing(WorkItem item, WorkItemRequest request, string type, string bodyField, string key, Person author) =>
        new(
            WorkItemOutcomes.Existing,
            item.Id,
            type,
            FieldText(item, Title) ?? request.Title,
            request.Project,
            FieldText(item, "System.AreaPath"),
            FieldText(item, "System.IterationPath"),
            FieldText(item, "System.State"),
            null,
            [],
            null,
            [],
            new Dictionary<string, string>(),
            bodyField,
            key,
            item.Id is { } id ? WorkItemLinks.Browser(organizationUrl, request.Project, id) : null,
            author.DisplayName,
            Notice: "A work item of yours with the same type, title and key already exists, so none was created. It was left as it is; "
                + "pass a new --key to create another.");

    /// <summary>What the duplicate search matches on: an unanswered create of another title with the same key is another item.</summary>
    private static string UnansweredIdentity(string type, string title, string key) =>
        $"{type}\n{title}\n{key}".ToLowerInvariant();

    /// <summary>The search found nothing, but a create of this item sent moments ago may still be saved.</summary>
    private void RefuseWhileUnanswered(string identity)
    {
        if (UnansweredCreate.SentAt(organizationUrl, identity) is { } sentAt && UnansweredCreate.MayStillBeSaving(sentAt, clock.GetUtcNow()))
        {
            string retryAt = (sentAt + UnansweredCreate.SettleTime).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            throw new WriteException(
                "azureDevOps",
                "createUnanswered",
                $"An earlier run sent this work item at {sentAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} UTC and got no answer, so Azure DevOps may still be saving it. "
                    + $"Run the same command again after {retryAt} UTC: it returns that item if it was saved, and creates it otherwise.",
                ExitCodes.Error,
                transient: true);
        }
    }

    /// <summary>The <c>--field</c> values in the type each field has, checked against the project's and the type's fields.</summary>
    internal async Task<IReadOnlyList<FieldValue>> ConvertFieldsAsync(
        string project,
        string type,
        IReadOnlyList<KeyValuePair<string, string>> fields,
        HashSet<string> typeFields,
        Person author,
        CancellationToken cancellationToken)
    {
        if (fields.Count == 0)
        {
            return [];
        }

        Dictionary<string, WorkItemField2> definitions = (await AzureDevOpsCall.RunAsync(() => client.GetFieldsAsync(project, cancellationToken), cancellationToken))
            .Where(definition => definition.ReferenceName is not null)
            .ToDictionary(definition => definition.ReferenceName, StringComparer.OrdinalIgnoreCase);
        var values = new List<FieldValue>(fields.Count);
        foreach ((string name, string value) in fields)
        {
            WorkItemField2 definition = definitions.TryGetValue(name, out WorkItemField2? known)
                ? known
                : throw WriteException.Rejected("fieldNotFound", $"Project {project} has no field '{name}'. Name fields by reference name, such as Microsoft.VSTS.Common.Priority.");
            string field = definition.ReferenceName;
            if (!typeFields.Contains(field))
            {
                throw WriteException.Rejected("fieldNotOnType", $"Type {type} has no field {field}. 'ado-read work-item type list --full' shows each type's fields.");
            }

            if (definition.ReadOnly)
            {
                throw WriteException.Rejected("fieldReadOnly", $"{field} is read-only; Azure DevOps sets it.");
            }

            values.Add(definition.Type == FieldType.Identity
                ? await PersonFieldAsync(field, value, author, cancellationToken)
                : WorkItemFieldValues.Convert(field, definition.Type, value));
        }

        return values;
    }

    private async Task<FieldValue> PersonFieldAsync(string field, string value, Person author, CancellationToken cancellationToken)
    {
        (MentionDocument person, string account) = await ResolvePersonAsync(value, "person", author, cancellationToken);
        return new FieldValue(field, account, person.DisplayName is { } name ? $"{name} ({person.Input})" : person.Input, IsMarkdown: false);
    }

    /// <summary>
    /// <c>me</c> is the token owner; anything else is a mail address that must match exactly one active
    /// person. Identity fields take the account name, so an identity ID, which has none to send, is refused.
    /// </summary>
    internal async Task<(MentionDocument Person, string Account)> ResolvePersonAsync(string input, string role, Person author, CancellationToken cancellationToken)
    {
        if (string.Equals(input, "me", StringComparison.OrdinalIgnoreCase))
        {
            return author.Account is { } account
                ? (new MentionDocument(input, author.Id, author.DisplayName), account)
                : throw WriteException.Rejected($"{role}NotFound", "Azure DevOps didn't say your account name, so 'me' can't be assigned. Name yourself by mail address.");
        }

        if (Guid.TryParse(input, out _))
        {
            throw WriteException.Rejected($"invalid{char.ToUpperInvariant(role[0])}{role[1..]}", $"Name the {role} by mail address, or 'me'; a work item takes no identity ID.");
        }

        MentionDocument resolved = (await CommentComposer.ResolvePeopleAsync(people, [input], role, cancellationToken))[0];
        return (resolved, input);
    }

    /// <summary>
    /// A path (<c>Payments\Sprint 12</c>, with or without the project) or the name of one sprint. A name
    /// two sprints share is refused, as is one no sprint has.
    /// </summary>
    internal async Task<string> ResolveSprintAsync(string project, string sprint, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> paths = await AzureDevOpsCall.RunAsync(() => client.GetIterationPathsAsync(project, cancellationToken), cancellationToken);
        string wanted = sprint.Trim('\\');
        string[] matches = wanted.Contains('\\', StringComparison.Ordinal)
            ? [.. paths.Where(path => string.Equals(path, wanted, StringComparison.OrdinalIgnoreCase) || string.Equals(path, $"{project}\\{wanted}", StringComparison.OrdinalIgnoreCase))]
            : [.. paths.Where(path => string.Equals(path[(path.LastIndexOf('\\') + 1)..], wanted, StringComparison.OrdinalIgnoreCase))];
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw WriteException.Rejected("sprintNotFound", $"Project {project} has no sprint '{sprint}'. 'ado-read sprint list' shows them."),
            _ => throw WriteException.Rejected("sprintAmbiguous", $"{matches.Length} sprints are named '{sprint}': {string.Join(", ", matches)}. Name one by its path.")
        };
    }

    internal async Task<Uri> ParentUrlAsync(int parentId, CancellationToken cancellationToken)
    {
        WorkItem parent = await AzureDevOpsCall.RunAsync(
            () => client.GetWorkItemAsync(parentId, cancellationToken),
            cancellationToken,
            WriteException.NotFound("parentNotFound", $"Work item {parentId} was not found or the token cannot read it."));
        return Uri.TryCreate(parent.Url, UriKind.Absolute, out Uri? url)
            ? url
            : new Uri(organizationUrl, $"_apis/wit/workItems/{parentId}");
    }

    /// <summary>The artifact link Azure DevOps uses for a pull request: project, repository and ID.</summary>
    internal async Task<IReadOnlyList<string>> PullRequestLinksAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken)
    {
        var links = new List<string>(ids.Count);
        foreach (int id in ids)
        {
            (_, PullRequestLocation location) = await PullRequestLookup.FindAsync(pullRequests, id, cancellationToken);
            links.Add($"vstfs:///Git/PullRequestId/{location.ProjectId}%2F{location.RepositoryId}%2F{id}");
        }

        return links;
    }

    /// <summary>The body, the footer naming the agent when one is named, and the hidden marker.</summary>
    private static string Compose(WorkItemRequest request, Person author, string key)
    {
        string body = request.Body ?? string.Empty;
        if (request.Agent is not null)
        {
            string footer = $"🤖 *Created by {CommentComposer.EscapeEmphasis(request.Agent)} on behalf of {CommentComposer.EscapeEmphasis(author.DisplayName)}*";
            body = body.Length == 0 ? footer : $"{body}\n\n---\n{footer}";
        }

        string marker = CommentMarker.Render(key);
        return body.Length == 0 ? marker : $"{body}\n\n{marker}";
    }

    private static JsonPatchDocument Patch(
        WorkItemRequest request,
        string bodyField,
        string body,
        string? iteration,
        string? assignee,
        IReadOnlyList<FieldValue> fields,
        Uri? parent,
        IReadOnlyList<string> pullRequestLinks)
    {
        var patch = new JsonPatchDocument();
        Field(patch, Title, request.Title);
        Field(patch, bodyField, body);
        Markdown(patch, bodyField);
        Field(patch, "System.AreaPath", request.Area);
        Field(patch, "System.IterationPath", iteration);
        Field(patch, "System.AssignedTo", assignee);
        Field(patch, "System.Tags", request.Tags.Count == 0 ? null : string.Join("; ", request.Tags));
        Field(patch, "System.State", request.State);
        foreach (FieldValue field in fields)
        {
            Field(patch, field.ReferenceName, field.Value);
            if (field.IsMarkdown)
            {
                Markdown(patch, field.ReferenceName);
            }
        }

        if (parent is not null)
        {
            Relation(patch, new WorkItemRelation { Rel = "System.LinkTypes.Hierarchy-Reverse", Url = parent.AbsoluteUri });
        }

        foreach (string link in pullRequestLinks)
        {
            Relation(patch, new WorkItemRelation
            {
                Rel = "ArtifactLink",
                Url = link,
                Attributes = new Dictionary<string, object> { ["name"] = "Pull Request" }
            });
        }

        return patch;
    }

    private static void Field(JsonPatchDocument patch, string field, object? value)
    {
        if (value is not null)
        {
            patch.Add(new JsonPatchOperation { Operation = Operation.Add, Path = $"/fields/{field}", Value = value });
        }
    }

    /// <summary>Saves a rich-text field as Markdown, as work-item comments are, instead of HTML.</summary>
    internal static void Markdown(JsonPatchDocument patch, string field) =>
        patch.Add(new JsonPatchOperation { Operation = Operation.Add, Path = $"/multilineFieldsFormat/{field}", Value = "Markdown" });

    private static void Relation(JsonPatchDocument patch, WorkItemRelation relation) =>
        patch.Add(new JsonPatchOperation { Operation = Operation.Add, Path = "/relations/-", Value = relation });

    /// <summary>
    /// A rule the process enforces, such as a required field or an unknown area, is refused with Azure
    /// DevOps' own reason: it names fields and values the command was given, not anyone else's data.
    /// </summary>
    internal static async Task<WorkItem> SaveAsync(Func<Task<WorkItem>> save, CancellationToken cancellationToken)
    {
        try
        {
            return await AzureDevOpsCall.RunAsync(save, cancellationToken);
        }
        catch (WriteException exception) when (exception.InnerException is VssServiceException refusal
            && (refusal is not VssServiceResponseException response || response.HttpStatusCode == HttpStatusCode.BadRequest))
        {
            throw new WriteException(
                "azureDevOps",
                "workItemRefused",
                $"Azure DevOps refused the work item: {refusal.Message}",
                ExitCodes.Error,
                innerException: exception);
        }
    }

    /// <summary>
    /// Saves the item, keeping the record of an unanswered create until Azure DevOps answers: a save or
    /// a refusal. A timeout, a transient failure or a crash leave it, so the next run waits for the item.
    /// </summary>
    private async Task<WorkItem> SaveAnsweredAsync(Func<Task<WorkItem>> save, string identity, CancellationToken cancellationToken)
    {
        UnansweredCreate.Mark(organizationUrl, identity, clock.GetUtcNow());
        try
        {
            WorkItem saved = await SaveAsync(save, cancellationToken);
            UnansweredCreate.Clear(organizationUrl, identity);
            return saved;
        }
        catch (WriteException refused) when (!refused.Transient)
        {
            UnansweredCreate.Clear(organizationUrl, identity);
            throw;
        }
    }

    internal static string? FieldText(WorkItem item, string field) =>
        item.Fields?.TryGetValue(field, out object? value) == true ? value?.ToString() : null;
}
