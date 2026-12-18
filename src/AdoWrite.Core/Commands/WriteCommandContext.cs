using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdoRead.AzureDevOps;
using AdoRead.Commands;
using AdoRead.Commands.Shared;
using AdoRead.Configuration;
using AdoRead.Output;
using AdoWrite.Approval;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using AdoWrite.Pipelines;
using AdoWrite.Reviews;
using AdoWrite.WorkItems;

namespace AdoWrite.Commands;

/// <summary>
/// Shared plumbing for the write commands: resolve the target and its input, load configuration,
/// check the organization, read the token, apply the whole-command timeout, open one session,
/// and map every expected failure onto a single JSON envelope and exit code. Nothing reaches Azure
/// DevOps until the target, the input and the configuration are valid. A write that is not a dry run follows
/// the rule <paramref name="approval"/> has for its command: it opens in an approval window of its own, posts, or is refused.
/// </summary>
internal sealed class WriteCommandContext(
    CommandServices services,
    IAdoWriteSessionFactory sessionFactory,
    WriteApproval approval,
    ToolCommandNames names)
{
    private readonly string _loginCommand = names.Root.Invocation("auth login");

    /// <summary>The <c>--batch</c> option of each write command, which every write command has.</summary>
    private readonly Dictionary<Command, Option<string?>> _batchOptions = [];

    /// <summary>Gives each of <paramref name="commands"/> its <c>--batch</c> option.</summary>
    public void AddBatchOption(IEnumerable<Command> commands)
    {
        foreach (Command command in commands)
        {
            var batch = new Option<string?>("--batch")
            {
                Description = "Add this write to the batch with this ID, from 'batch create', instead of opening a window for it. Its dry run runs now; 'batch submit' opens one window for the whole batch."
            };
            command.Options.Add(batch);
            _batchOptions[command] = batch;
        }
    }

    /// <summary>What the person approved, when this run is the approval window's post; null otherwise.</summary>
    public ApprovedPlan? Plan => approval.Plan;

    /// <summary>A comment command: the target is resolved first, then the draft is read and checked.</summary>
    public Task<int> RunAsync(
        string kind,
        ParseResult parseResult,
        CommentOptions options,
        Func<CommentTarget> resolveTarget,
        CancellationToken cancellationToken) =>
        RunAsync(
            kind,
            parseResult,
            options.Config,
            async token =>
            {
                CommentTarget target = resolveTarget();
                CommentDraft draft = await options.ReadDraftAsync(parseResult, token);
                if (!draft.DryRun && approval.Plan is { } plan)
                {
                    draft = draft with { ApprovedIterationId = plan.IterationId };
                }

                return new WriteTarget<PostedCommentDocument>(
                    target.Reference,
                    target.Query,
                    (session, configuration, requestToken) => target.PostAsync(session, configuration.OrganizationUrl, draft, requestToken),
                    draft.DryRun,
                    draft.Body,
                    draft.Attachments,
                    AlsoResolves: target.Resolves);
            },
            cancellationToken);

    /// <param name="prepare">Validates the command input without Azure DevOps and returns what to write.</param>
    public async Task<int> RunAsync<TDocument>(
        string kind,
        ParseResult parseResult,
        Option<string?> config,
        Func<CancellationToken, Task<WriteTarget<TDocument>>> prepare,
        CancellationToken cancellationToken)
    {
        bool compact = parseResult.GetValue(services.CompactOption);
        try
        {
            WriteTarget<TDocument> target = await prepare(cancellationToken);
            string? batchId = _batchOptions.TryGetValue(parseResult.CommandResult.Command, out Option<string?>? batchOption)
                && parseResult.GetValue(batchOption) is { } named
                    ? named.Trim()
                    : null;
            if (batchId is not null && target.IsPreview)
            {
                throw WriteException.Rejected("conflictingOptions", "--batch adds the write to a batch and runs its dry run already; leave out --dry-run.");
            }

            IReadOnlyList<string> kinds = ApprovalRules.KindsOf(kind, postsReply: target.Body is not null, resolves: target.AlsoResolves, editsWorkItems: target.AlsoEditsWorkItems);
            WriteRule rule = target.IsPreview ? WriteRule.Allow : approval.Rules.For(kinds);
            if (rule == WriteRule.Deny)
            {
                throw new WriteException(
                    "approval",
                    "writeDenied",
                    $"Not posted. {approval.Rules.DenialOf(kinds)} A dry run still works.",
                    ExitCodes.Error);
            }

            if (!target.IsPreview)
            {
                approval.Plan?.CheckAttachments(target.Attachments ?? []);
            }

            AdoReadConfiguration configuration = await services.ConfigurationStore.LoadAsync(
                parseResult.GetValue(config),
                cancellationToken);
            if (!target.Reference.IsFor(configuration.OrganizationUrl) || target.Links?.Any(link => !link.IsFor(configuration.OrganizationUrl)) == true)
            {
                throw WriteException.Rejected(
                    "organizationMismatch",
                    "The URL belongs to a different organization than the configured organization.");
            }

            string pat = services.PatProvider.GetRequiredPat(configuration.OrganizationUrl);
            if (batchId is not null)
            {
                return await AddToBatchAsync(kind, parseResult, target, configuration.OrganizationUrl, batchId, compact, cancellationToken);
            }

            if (rule == WriteRule.Ask)
            {
                return await RequestApprovalAsync(
                    kind,
                    parseResult,
                    target,
                    configuration.OrganizationUrl,
                    approval.Pending ?? throw new InvalidOperationException("A write that asks needs somewhere to wait."),
                    approval.Window ?? throw new InvalidOperationException("A write that asks needs a window."),
                    compact,
                    cancellationToken);
            }

            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(configuration.RequestTimeout);
            await using IAdoWriteSession session = sessionFactory.Create(configuration.OrganizationUrl, pat);
            WriteOutcome<TDocument> outcome = await target.WriteAsync(session, configuration, requestTimeout.Token);
            cancellationToken.ThrowIfCancellationRequested();
            var envelope = new SearchEnvelope<TDocument>(
                "1.0",
                kind,
                outcome.Failure is null ? "success" : "partial",
                target.Query,
                services.TimeProvider.GetUtcNow(),
                outcome.Results,
                outcome.Failure is null ? [] : [WithScopeHint(outcome.Failure, kind)]);
            await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
            return outcome.Failure is null ? ExitCodes.Success : ExitCodes.Partial;
        }
        catch (WriteException exception)
        {
            return await WriteErrorAsync(kind, WithScopeHint(exception.ToError(), kind), exception.ExitCode, compact, cancellationToken);
        }
        catch (ConfigurationException exception)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("configuration", null, exception.Code, exception.Message, false),
                ExitCodes.InvalidInputOrConfiguration,
                compact,
                cancellationToken);
        }
        catch (CredentialException exception)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("authentication", null, exception.Code, exception.Message, false),
                ExitCodes.Error,
                compact,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("azureDevOps", null, "timeout", WriteException.TimeoutMessage, true),
                ExitCodes.Error,
                compact,
                CancellationToken.None);
        }
    }

    private async Task<int> RequestApprovalAsync<TDocument>(
        string kind,
        ParseResult parseResult,
        WriteTarget<TDocument> target,
        Uri organization,
        PendingWrites pending,
        IApprovalWindow window,
        bool compact,
        CancellationToken cancellationToken)
    {
        // Errors are sorted by code, so a refusal carries the ignored rules in its message, and stays the first error agents read.
        string ignoredRules = approval.Rules.Problem is { } problem ? $" {problem}" : "";
        ApprovalRequest request;
        try
        {
            request = pending.Save(kind, parseResult, target.Body, organization);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return await WriteErrorAsync(
                kind,
                new SearchError("approval", null, "approvalSaveFailed", $"Not posted. The write could not be saved for its approval window: {exception.Message}{ignoredRules}", false),
                ExitCodes.Error,
                compact,
                cancellationToken);
        }

        if (!window.Open(request.Id, cancellationToken))
        {
            // Withdrawn because the command was stopped: it says cancelled, and nothing was posted.
            cancellationToken.ThrowIfCancellationRequested();
            return await WriteErrorAsync(
                kind,
                new SearchError(
                    "approval",
                    null,
                    "approvalWindowUnavailable",
                    "Not posted. This write waits for its approval window, and none could open here, for example over SSH or without a desktop. "
                        + "Run the write on the person's desktop, or an administrator can allow this command for this machine."
                        + ignoredRules,
                    false),
                ExitCodes.Error,
                compact,
                cancellationToken);
        }

        var envelope = new SearchEnvelope<PendingWriteDocument>(
            "1.0",
            kind,
            PendingWriteDocument.PendingApproval,
            target.Query,
            services.TimeProvider.GetUtcNow(),
            [new PendingWriteDocument(
                PendingWriteDocument.PendingApproval,
                request.Id,
                "Not posted yet. A window is open where the person the token belongs to reads it and types the code it shows to post it, or cancels it. "
                    + "Don't assume it was posted: check later with ado-read.")],
            approval.Rules.Problem is { } ignored ? [new SearchError("approval", null, "approvalRulesIgnored", ignored, false)] : []);
        // A window holds the write now, so the agent is told so even when it stopped the command meanwhile.
        await services.JsonOutput.WriteAsync(envelope, compact, CancellationToken.None);
        return ExitCodes.Success;
    }

    /// <summary>
    /// Freezes the write into its batch, then runs its dry run from what was frozen, as the batch's window
    /// will. A write whose dry run fails is taken out again, and the agent gets the dry run's error;
    /// otherwise it gets the dry run's results and the write's number in the batch. Nothing is posted.
    /// </summary>
    private async Task<int> AddToBatchAsync<TDocument>(
        string kind,
        ParseResult parseResult,
        WriteTarget<TDocument> target,
        Uri organization,
        string batchId,
        bool compact,
        CancellationToken cancellationToken)
    {
        BatchStore batches = approval.Batches ?? throw new InvalidOperationException("A write with --batch needs somewhere to keep its batch.");
        ApprovalRequest request;
        try
        {
            request = batches.Stage(batchId, kind, parseResult, target.Body, organization);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new WriteException("approval", "batchSaveFailed", $"Not added. The write could not be saved in batch {batchId}: {exception.Message}", ExitCodes.Error);
        }

        var runner = new ApprovalRunner(services.ConfigurationStore, sessionFactory, services.CredentialVault, services.TokenOwners, services.TimeProvider, rules: () => approval.Rules);
        JsonElement preview;
        int exitCode;
        int item;
        try
        {
            (preview, exitCode) = await runner.RunWithExitCodeAsync(request, preview: true, cancellationToken);
            if (ApprovalPreview.Error(preview) is not null)
            {
                batches.Discard(batchId, request.Id);
                await services.JsonOutput.WriteAsync(
                    ApprovalPreview.RefusedBeforeSending(preview) ? RefusalEnvelope(kind, preview) : (object)preview,
                    compact,
                    CancellationToken.None);
                return exitCode == ExitCodes.Success ? ExitCodes.Error : exitCode;
            }

            item = await batches.PublishAsync(batchId, request.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            batches.Discard(batchId, request.Id);
            throw new WriteException("approval", "batchSaveFailed", $"Not added. The write could not be saved in batch {batchId}: {exception.Message}", ExitCodes.Error);
        }
        catch
        {
            // A write whose dry run didn't finish, or that came too late for the batch, is never part of it.
            batches.Discard(batchId, request.Id);
            throw;
        }

        var envelope = new SearchEnvelope<BatchedWriteDocument>(
            "1.0",
            kind,
            "success",
            target.Query,
            services.TimeProvider.GetUtcNow(),
            [new BatchedWriteDocument(BatchedWriteDocument.Batched, batchId, item, preview.GetProperty("results"))],
            []);
        await services.JsonOutput.WriteAsync(envelope, compact, CancellationToken.None);
        return ExitCodes.Success;
    }

    /// <summary>A refusal of the runner's own, such as a configuration that changed meanwhile, as the error envelope every command returns.</summary>
    private SearchEnvelope<object> RefusalEnvelope(string kind, JsonElement refusal)
    {
        JsonElement error = refusal.GetProperty("errors")[0];
        return SearchEnvelopeFactory.Error(
            kind,
            [new SearchError("approval", null, error.GetProperty("code").GetString() ?? "refused", error.GetProperty("message").GetString() ?? string.Empty, false)],
            services.TimeProvider.GetUtcNow());
    }

    /// <summary>A refused token's error names the scopes this command needs and the login that replaces the token.</summary>
    private SearchError WithScopeHint(SearchError error, string kind) =>
        error with { Message = TokenScopeHint.AppendTo(error.Code, error.Message, ScopesFor(kind), _loginCommand) };

    private static string ScopesFor(string kind) => kind switch
    {
        CommentKinds.WorkItemComment => "Work Items (Read & write), plus Identity (Read) to mention people by mail address",
        CommentEditKinds.WorkItemCommentUpdate => "Work Items (Read & write)",
        CommentEditKinds.PullRequestCommentUpdate => "Code (Read & write)",
        CommentKinds.PullRequestComment or CommentKinds.PullRequestReply => "Code (Read & write), plus Identity (Read) to mention people by mail address",
        ReviewKinds.PullRequestRequeue or ReviewKinds.PullRequestVote => "Code (Read & write)",
        LifecycleKinds.PullRequestMerge or LifecycleKinds.PullRequestAbandon or LifecycleKinds.PullRequestReactivate => "Code (Read & write)",
        PullRequestUpdateKinds.PullRequestUpdate => "Code (Read & write), plus Identity (Read) to add reviewers by mail address and Work Items (Read & write) to link work items",
        CreateKinds.PullRequestCreate => "Code (Read & write), plus Identity (Read) to add reviewers by mail address",
        ThreadKinds.PullRequestResolve or ThreadKinds.PullRequestUnresolve => "Code (Read & write), plus Identity (Read) to mention people by mail address",
        WorkItemKinds.WorkItemCreate => "Work Items (Read & write), plus Identity (Read) to assign people by mail address and Code (Read) to link pull requests",
        WorkItemKinds.WorkItemUpdate => "Work Items (Read & write)",
        PipelineKinds.RunCreate or PipelineKinds.RunCancel or PipelineKinds.StageApprove or PipelineKinds.StageReject => "Build (Read & execute)",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown write command.")
    };

    private async Task<int> WriteErrorAsync(
        string kind,
        SearchError error,
        int exitCode,
        bool compact,
        CancellationToken cancellationToken)
    {
        SearchEnvelope<object> envelope = SearchEnvelopeFactory.Error(kind, [error], services.TimeProvider.GetUtcNow());
        if (exitCode == ExitCodes.NotFound)
        {
            envelope = envelope with { Status = "notFound" };
        }

        await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
        return exitCode;
    }
}

/// <summary>
/// What a write command acts on: the parsed reference, the query echoed in the envelope, and the write
/// itself, which gets the loaded configuration. <see cref="IsPreview"/> marks a dry run, which never waits for approval; <see cref="Body"/> is
/// the text read from <c>--body</c> or <c>--body-file</c>, which a write waiting for approval keeps, and
/// <see cref="Attachments"/> the files it uploads. <see cref="Links"/> are other resources it names by ID or
/// URL, such as a new work item's parent; like the target, each must be in the configured organization.
/// <see cref="AlsoResolves"/> marks a comment that resolves its thread too, and <see cref="AlsoEditsWorkItems"/> a pull-request update that links work items.
/// </summary>
internal sealed record WriteTarget<TDocument>(
    AdoReference Reference,
    object Query,
    Func<IAdoWriteSession, AdoReadConfiguration, CancellationToken, Task<WriteOutcome<TDocument>>> WriteAsync,
    bool IsPreview,
    string? Body = null,
    IReadOnlyList<CommentAttachment>? Attachments = null,
    IReadOnlyList<AdoReference>? Links = null,
    bool AlsoResolves = false,
    bool AlsoEditsWorkItems = false);

/// <summary>A write waiting in its approval window: nothing was posted yet.</summary>
internal sealed record PendingWriteDocument(string Outcome, string ApprovalId, string Message)
{
    public const string PendingApproval = "pendingApproval";
}

/// <summary>
/// A write added to a batch: nothing was posted yet. <see cref="Item"/> is its number in the batch, from 1,
/// and <see cref="Preview"/> the results of its dry run, as the command's <c>--dry-run</c> returns them.
/// </summary>
internal sealed record BatchedWriteDocument(string Outcome, string BatchId, int Item, JsonElement Preview)
{
    public const string Batched = "batched";
}

/// <summary>What a write did. With a <see cref="Failure"/> the results are partial: the write stopped part-way.</summary>
internal sealed record WriteOutcome<TDocument>(IReadOnlyList<TDocument> Results, SearchError? Failure = null);

/// <summary>
/// What a comment command posts to: the parsed reference, the query echoed in the envelope, and the post
/// itself. <see cref="Resolves"/> marks a comment whose thread is resolved after it is posted.
/// </summary>
internal sealed record CommentTarget(
    AdoReference Reference,
    CommentQuery Query,
    Func<IAdoWriteSession, Uri, CommentDraft, CancellationToken, Task<WriteOutcome<PostedCommentDocument>>> PostAsync,
    bool Resolves = false);

internal sealed record CommentQuery(
    int Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ThreadId = null);
