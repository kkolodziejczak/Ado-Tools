using System.CommandLine;
using System.Text.Json.Serialization;
using AdoRead.Commands;
using AdoRead.Commands.Shared;
using AdoWrite.Approval;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using AdoWrite.WorkItems;

namespace AdoWrite.Commands;

/// <summary>
/// Work-item writes: <c>create</c> creates a work item of any type the project has, <c>update</c> moves
/// one to another state, and <c>comment</c> adds one Markdown comment to its discussion.
/// </summary>
public static class WorkItemWriteModule
{
    public static CommandModule Definition { get; } = Create(new AdoWriteSessionFactory(), WriteApproval.ForThisMachine());

    public static CommandModule Create(IAdoWriteSessionFactory sessionFactory, WriteApproval approval) => new(
        "work-item",
        "Create a work item, move one to another state, or comment in its discussion.",
        (target, names, services) => Configure(target, new WriteCommandContext(services, sessionFactory, approval, names), services.TimeProvider));

    private static IReadOnlyDictionary<Command, string> Configure(Command target, WriteCommandContext context, TimeProvider clock)
    {
        Command create = CreateCreateCommand(context, clock);
        Command update = CreateUpdateCommand(context);
        Command commentCreate = CreateCommentCommand(context);
        Command commentUpdate = CreateCommentUpdateCommand(context);
        var comment = new Command("comment", "Comments in a work item's discussion: add one, or edit one you wrote.");
        comment.Subcommands.Add(commentCreate);
        comment.Subcommands.Add(commentUpdate);
        target.Subcommands.Add(create);
        target.Subcommands.Add(update);
        target.Subcommands.Add(comment);
        var kinds = new Dictionary<Command, string>
        {
            [create] = WorkItemKinds.WorkItemCreate,
            [update] = WorkItemKinds.WorkItemUpdate,
            [commentCreate] = CommentKinds.WorkItemComment,
            [commentUpdate] = CommentEditKinds.WorkItemCommentUpdate
        };
        context.AddBatchOption(kinds.Keys);
        return kinds;
    }

    private static Command CreateUpdateCommand(WriteCommandContext context)
    {
        Argument<string> reference = CreateReferenceArgument();
        var state = new Option<string?>("--state") { Description = "The state to move the work item to, such as Active or Closed. 'ado-read work-item type list --full' shows each type's states." };
        var reason = new Option<string?>("--reason") { Description = "Reason for the move to --state. Defaults to the reason the process gives it." };
        var title = new Option<string?>("--title") { Description = "New title." };
        var assignee = new Option<string?>("--assignee") { Description = "Assign it: 'me' for the token owner, a mail address, or 'none' to unassign it." };
        var area = new Option<string?>("--area") { Description = @"Move it to this area path, for example 'Payments\Checkout'." };
        var sprint = new Option<string?>("--sprint") { Description = @"Move it to this sprint, by name or path, for example 'Sprint 12'." };
        var tag = new Option<string[]>("--tag") { Description = "Add a tag. Repeat for several." };
        var removeTag = new Option<string[]>("--remove-tag") { Description = "Take a tag off. Repeat for several." };
        var parent = new Option<string?>("--parent") { Description = "Make it a child of this work item, by ID or URL, in place of its current parent." };
        var pullRequest = new Option<string[]>("--pr") { Description = "Link a pull request by ID or URL. Repeat for several; one already linked is left alone." };
        var field = new Option<string[]>("--field") { Description = "Set another field: <reference-name>=<value>, for example Microsoft.VSTS.Common.Priority=2. Repeat for several." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Let Azure DevOps check the change against its rules and show each value before and after, without changing anything." };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var command = new Command(
            "update",
            "Change a work item: move it to another state, retitle, assign or unassign it, change its area, sprint, tags, parent or fields, or link pull requests. "
                + "Only what differs is sent, and an item someone changed meanwhile is not overwritten.");
        command.Arguments.Add(reference);
        foreach (Option option in new Option[] { state, reason, title, assignee, area, sprint, tag, removeTag, parent, pullRequest, field, dryRun, config })
        {
            command.Options.Add(option);
        }

        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            WorkItemKinds.WorkItemUpdate,
            parseResult,
            config,
            _ =>
            {
                AdoReference workItem = ParseReference(parseResult.GetValue(reference));
                string? stateName = Clean(parseResult.GetValue(state));
                string? reasonText = Clean(parseResult.GetValue(reason));
                if (reasonText is not null && stateName is null)
                {
                    throw WriteException.Rejected("stateRequired", "--reason is the reason for a move, so it needs --state.");
                }

                string? titleText = Clean(parseResult.GetValue(title));
                if (titleText is { Length: > WorkItemRequest.MaxTitleLength })
                {
                    throw WriteException.Rejected("titleTooLong", $"The title has {titleText.Length} characters; Azure DevOps keeps {WorkItemRequest.MaxTitleLength}.");
                }

                AdoReference? parentReference = Clean(parseResult.GetValue(parent)) is { } parentText ? ParseWorkItem(parentText, "--parent") : null;
                AdoReference[] pullRequestReferences = [.. (parseResult.GetValue(pullRequest) ?? []).Select(ParsePullRequest)];
                var change = new WorkItemChange(
                    stateName,
                    reasonText,
                    titleText,
                    Clean(parseResult.GetValue(assignee)),
                    Clean(parseResult.GetValue(area)),
                    Clean(parseResult.GetValue(sprint)),
                    ReadTags(parseResult.GetValue(tag) ?? []),
                    ReadTags(parseResult.GetValue(removeTag) ?? []),
                    parentReference?.Id,
                    [.. pullRequestReferences.Select(pr => pr.Id).Distinct()],
                    WorkItemFieldValues.Parse(parseResult.GetValue(field) ?? []));
                if (change.Reason is not null && change.Fields.Any(field => string.Equals(field.Key, "System.Reason", StringComparison.OrdinalIgnoreCase)))
                {
                    throw WriteException.Rejected("conflictingOptions", "--reason sets System.Reason; leave out --field System.Reason.");
                }

                if (change is { State: null, Title: null, Assignee: null, Area: null, Sprint: null, AddTags.Count: 0, RemoveTags.Count: 0, Parent: null, PullRequests.Count: 0, Fields.Count: 0 })
                {
                    throw WriteException.Rejected("changeRequired", "Say what to change: --state, --title, --assignee, --area, --sprint, --tag, --remove-tag, --parent, --pr or --field.");
                }

                bool preview = parseResult.GetValue(dryRun);
                int? approvedRevision = preview ? null : context.Plan?.Revision;
                return Task.FromResult(new WriteTarget<UpdatedWorkItemDocument>(
                    workItem,
                    new WorkItemUpdateQuery(workItem.Id, stateName, reasonText),
                    async (session, configuration, token) =>
                        new WriteOutcome<UpdatedWorkItemDocument>(
                        [
                            await new WorkItemUpdater(session.WorkItemEdits, session.People, session.PullRequests, configuration.OrganizationUrl)
                                .UpdateAsync(workItem.Id, change, approvedRevision, preview, token)
                        ]),
                    preview,
                    Links: [.. pullRequestReferences, .. parentReference is null ? Array.Empty<AdoReference>() : [parentReference]]));
            },
            cancellationToken));
        return command;
    }

    private static Argument<string> CreateReferenceArgument() => new("id-or-url")
    {
        Description = "Positive work-item ID or Azure DevOps work-item URL."
    };

    private static AdoReference ParseReference(string? value) =>
        AdoReferenceParser.ParseWorkItem(value)
        ?? throw WriteException.Rejected("invalidWorkItemId", "The work-item reference must be a positive integer or an Azure DevOps work-item URL.");

    private static Command CreateCreateCommand(WriteCommandContext context, TimeProvider clock)
    {
        var project = new Option<string?>("--project") { Description = "Project to create the work item in. Defaults to the configured project." };
        var type = new Option<string?>("--type") { Description = "Work-item type, such as Bug, Task, 'User Story' or a custom type. 'ado-read work-item type list' shows them." };
        var title = new Option<string?>("--title") { Description = "Title of the work item." };
        var body = new Option<string?>("--body") { Description = "Description in Markdown; a type with Repro Steps, such as Bug, gets it there. Use --body-file for longer text." };
        var bodyFile = new Option<string?>("--body-file") { Description = "Read the Markdown body from this UTF-8 file, or from standard input when the path is '-'." };
        var agent = new Option<string?>("--agent")
        {
            Description = "The AI agent and model that wrote the work item, for example \"Claude Opus 5.5\". Adds a footer naming it and you to the body."
        };
        var area = new Option<string?>("--area") { Description = @"Area path, for example 'Payments\Checkout'. Defaults to the project's default area." };
        var sprint = new Option<string?>("--sprint") { Description = @"Sprint by name or path, for example 'Sprint 12' or 'Payments\Sprint 12'." };
        var assignee = new Option<string?>("--assignee") { Description = "Assign it: 'me' for the token owner, or a mail address." };
        var tag = new Option<string[]>("--tag") { Description = "Add a tag. Repeat for several." };
        var parent = new Option<string?>("--parent") { Description = "Make it a child of this work item, by ID or URL; for example a task or defect under a user story." };
        var pullRequest = new Option<string[]>("--pr") { Description = "Link a pull request by ID or URL. Repeat for several." };
        var field = new Option<string[]>("--field")
        {
            Description = "Set another field: <reference-name>=<value>, for example Microsoft.VSTS.Common.Priority=2. Repeat for several."
        };
        var state = new Option<string?>("--state") { Description = "State to create it in. Defaults to the type's first state; the process may refuse others." };
        var key = new Option<string?>("--key")
        {
            Description = "Duplicate key of letters, digits and . : - _. A work item of yours with the same type, title and key is returned instead of creating another. Defaults to a hash of the content."
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "Let Azure DevOps check the work item against its rules and show the body, without creating anything." };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var command = new Command(
            "create",
            "Create a work item of any type the project has. Running the same command again returns the earlier item instead of creating a second one.");
        foreach (Option option in new Option[] { project, type, title, body, bodyFile, agent, area, sprint, assignee, tag, parent, pullRequest, field, state, key, dryRun, config })
        {
            command.Options.Add(option);
        }

        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            WorkItemKinds.WorkItemCreate,
            parseResult,
            config,
            async token =>
            {
                string typeName = Clean(parseResult.GetValue(type))
                    ?? throw WriteException.Rejected("typeRequired", "--type must name the work-item type, such as Bug or Task. 'ado-read work-item type list' shows them.");
                string titleText = Clean(parseResult.GetValue(title))
                    ?? throw WriteException.Rejected("titleRequired", "--title must give the work item a title.");
                if (titleText.Length > WorkItemRequest.MaxTitleLength)
                {
                    throw WriteException.Rejected("titleTooLong", $"The title has {titleText.Length} characters; Azure DevOps keeps {WorkItemRequest.MaxTitleLength}.");
                }

                string? text = await ReadBodyAsync(parseResult.GetValue(body), parseResult.GetValue(bodyFile), token);
                string? projectName = Clean(parseResult.GetValue(project));
                string? keyText = Clean(parseResult.GetValue(key));
                if (keyText is not null && !CommentMarker.IsValidKey(keyText))
                {
                    throw WriteException.Rejected("invalidKey", "--key must be 1 to 64 letters, digits, dots, colons, dashes or underscores.");
                }

                bool preview = parseResult.GetValue(dryRun);
                IReadOnlyList<string> tags = ReadTags(parseResult.GetValue(tag) ?? []);
                AdoReference? parentReference = Clean(parseResult.GetValue(parent)) is { } parentText ? ParseWorkItem(parentText, "--parent") : null;
                AdoReference[] pullRequestReferences = [.. (parseResult.GetValue(pullRequest) ?? []).Select(ParsePullRequest)];
                IReadOnlyList<KeyValuePair<string, string>> fields = WorkItemFieldValues.Parse(parseResult.GetValue(field) ?? []);
                string? agentName = CommentDraft.CheckAgent(Clean(parseResult.GetValue(agent)));
                string? areaPath = Clean(parseResult.GetValue(area));
                string? sprintName = Clean(parseResult.GetValue(sprint));
                string? assigneeName = Clean(parseResult.GetValue(assignee));
                string? stateName = Clean(parseResult.GetValue(state));
                return new WriteTarget<CreatedWorkItemDocument>(
                    new AdoReference(0, null),
                    new WorkItemCreateQuery(projectName, typeName, titleText),
                    async (session, configuration, requestToken) =>
                    {
                        string projectToUse = projectName ?? Clean(configuration.DefaultProject)
                            ?? throw WriteException.Rejected("projectRequired", "No project given and none configured. Pass --project, or store one with 'ado-write config set --project <name>'.");
                        var request = new WorkItemRequest(
                            projectToUse,
                            typeName,
                            titleText,
                            text,
                            agentName,
                            areaPath,
                            sprintName,
                            assigneeName,
                            tags,
                            parentReference?.Id,
                            [.. pullRequestReferences.Select(reference => reference.Id).Distinct()],
                            fields,
                            stateName,
                            keyText,
                            preview);
                        CreatedWorkItemDocument created = await new WorkItemCreator(session.WorkItemEdits, session.People, session.PullRequests, configuration.OrganizationUrl, clock)
                            .CreateAsync(request, requestToken);
                        return new WriteOutcome<CreatedWorkItemDocument>([created]);
                    },
                    preview,
                    text,
                    Links: [.. pullRequestReferences, .. parentReference is null ? Array.Empty<AdoReference>() : [parentReference]]);
            },
            cancellationToken));
        return command;
    }

    /// <summary>At most one of the two gives the body; a body may not plant a duplicate marker.</summary>
    private static async Task<string?> ReadBodyAsync(string? body, string? bodyFile, CancellationToken cancellationToken)
    {
        if (body is not null && bodyFile is not null)
        {
            throw WriteException.Rejected("conflictingOptions", "Give the body with --body or --body-file, not both.");
        }

        string? text = (body ?? (bodyFile is null ? null : await CommentOptions.ReadBodyFileAsync(bodyFile, cancellationToken)))?.ReplaceLineEndings("\n").Trim();
        return text?.Contains(CommentMarker.Prefix, StringComparison.Ordinal) == true
            ? throw WriteException.Rejected("invalidBody", "The body must not contain an ado-write marker.")
            : string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>Azure DevOps separates tags with semicolons, so a tag can't contain one.</summary>
    private static string[] ReadTags(string[] values)
    {
        string[] tags = [.. values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        return tags.Any(tag => tag.Contains(';', StringComparison.Ordinal))
            ? throw WriteException.Rejected("invalidTag", "A tag can't contain ';'. Repeat --tag for several tags.")
            : tags;
    }

    private static AdoReference ParseWorkItem(string value, string option) =>
        AdoReferenceParser.ParseWorkItem(value)
        ?? throw WriteException.Rejected("invalidWorkItemId", $"{option} must be a positive work-item ID or an Azure DevOps work-item URL.");

    private static AdoReference ParsePullRequest(string value) =>
        AdoReferenceParser.ParsePullRequest(value)
        ?? throw WriteException.Rejected("invalidPullRequestId", "--pr must be a positive pull-request ID or an Azure DevOps pull-request URL.");

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Command CreateCommentUpdateCommand(WriteCommandContext context)
    {
        Argument<string> reference = CreateReferenceArgument();
        return CommentUpdateCommand.Create(
            context,
            CommentEditKinds.WorkItemCommentUpdate,
            "Replace the text of a work-item comment you wrote. The window shows what changes, line by line.",
            reference,
            [],
            parseResult =>
            {
                AdoReference workItem = ParseReference(parseResult.GetValue(reference));
                return new CommentEditTarget(
                    workItem,
                    null,
                    (session, editor, commentId, draft, token) => editor.EditWorkItemCommentAsync(session.WorkItems, workItem.Id, commentId, draft, token));
            });
    }

    private static Command CreateCommentCommand(WriteCommandContext context)
    {
        Argument<string> reference = CreateReferenceArgument();
        var options = new CommentOptions();
        var command = new Command("create", "Add a comment to a work item's discussion.");
        command.Arguments.Add(reference);
        options.AddTo(command);
        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            CommentKinds.WorkItemComment,
            parseResult,
            options,
            () =>
            {
                AdoReference workItem = ParseReference(parseResult.GetValue(reference));
                return new CommentTarget(
                    workItem,
                    new CommentQuery(workItem.Id),
                    async (session, organizationUrl, draft, token) => new WriteOutcome<PostedCommentDocument>(
                    [
                        await new WorkItemCommenter(session.WorkItems, session.People, organizationUrl)
                            .CommentAsync(workItem.Id, draft, token)
                    ]));
            },
            cancellationToken));
        return command;
    }
}

internal sealed record WorkItemCreateQuery(string? Project, string Type, string Title);

internal sealed record WorkItemUpdateQuery(
    int Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);
