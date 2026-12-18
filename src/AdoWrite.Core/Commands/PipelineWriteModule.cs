using System.CommandLine;
using AdoRead.Commands;
using AdoRead.Commands.Shared;
using AdoRead.Configuration;
using AdoWrite.Approval;
using AdoWrite.AzureDevOps;
using AdoWrite.Comments;
using AdoWrite.Pipelines;
using AdoWrite.Reviews;

namespace AdoWrite.Commands;

/// <summary>
/// Pipeline writes, named resource first: <c>run create</c> starts a run on a branch with parameters,
/// <c>run cancel</c> stops one, and <c>stage approve</c> and <c>stage reject</c> decide the approval a
/// stage waits for, such as a deployment to test.
/// </summary>
public static class PipelineWriteModule
{
    public static CommandModule Definition { get; } = Create(new AdoWriteSessionFactory(), WriteApproval.ForThisMachine());

    public static CommandModule Create(IAdoWriteSessionFactory sessionFactory, WriteApproval approval) => new(
        "pipeline",
        "Start a pipeline run, cancel one, or approve or reject a stage that waits for approval.",
        (target, names, services) => Configure(target, new WriteCommandContext(services, sessionFactory, approval, names), services.TimeProvider));

    private static IReadOnlyDictionary<Command, string> Configure(Command target, WriteCommandContext context, TimeProvider clock)
    {
        Command create = CreateRunCommand(context, clock);
        Command cancel = CreateCancelCommand(context, clock);
        Command approve = CreateStageCommand(context, clock, "approve", PipelineKinds.StageApprove, approve: true);
        Command reject = CreateStageCommand(context, clock, "reject", PipelineKinds.StageReject, approve: false);
        var run = new Command("run", "Runs of a pipeline: start one, or cancel one.");
        run.Subcommands.Add(create);
        run.Subcommands.Add(cancel);
        var stage = new Command("stage", "Stages of a run: approve or reject the approval one waits for.");
        stage.Subcommands.Add(approve);
        stage.Subcommands.Add(reject);
        target.Subcommands.Add(run);
        target.Subcommands.Add(stage);
        var kinds = new Dictionary<Command, string>
        {
            [create] = PipelineKinds.RunCreate,
            [cancel] = PipelineKinds.RunCancel,
            [approve] = PipelineKinds.StageApprove,
            [reject] = PipelineKinds.StageReject
        };
        context.AddBatchOption(kinds.Keys);
        return kinds;
    }

    private static Command CreateRunCommand(WriteCommandContext context, TimeProvider clock)
    {
        var pipeline = new Argument<string>("pipeline") { Description = @"The pipeline by name, by folder and name such as \Deploy\Web, or by ID." };
        var branch = new Option<string?>("--branch") { Description = "Branch to run it on, for example main or refs/heads/main." };
        var parameter = new Option<string[]>("--parameter") { Description = "A runtime parameter of the pipeline: <name>=<value>, for example environment=dev. Repeat for several." };
        var project = CreateProjectOption();
        var dryRun = new Option<bool>("--dry-run") { Description = "Let Azure DevOps check the run and its parameters without starting it." };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var command = new Command(
            "create",
            "Start a run of a pipeline on a branch, with runtime parameters. A run you started with the same branch and parameters in the last 10 minutes is returned instead of starting another.");
        command.Arguments.Add(pipeline);
        foreach (Option option in new Option[] { branch, parameter, project, dryRun, config })
        {
            command.Options.Add(option);
        }

        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            PipelineKinds.RunCreate,
            parseResult,
            config,
            _ =>
            {
                string name = Clean(parseResult.GetValue(pipeline)) ?? throw WriteException.Rejected("pipelineRequired", "Name the pipeline to run.");
                string branchRef = PullRequestRequest.RefName(
                    Clean(parseResult.GetValue(branch)) ?? throw WriteException.Rejected("branchRequired", "--branch must name the branch to run on."),
                    "--branch");
                IReadOnlyDictionary<string, string> parameters = ReadParameters(parseResult.GetValue(parameter) ?? []);
                string? projectName = Clean(parseResult.GetValue(project));
                bool preview = parseResult.GetValue(dryRun);
                return Task.FromResult(new WriteTarget<PipelineRunDocument>(
                    new AdoReference(0, null),
                    new PipelineRunQuery(name, branchRef, projectName),
                    async (session, configuration, token) => new WriteOutcome<PipelineRunDocument>(
                    [
                        await Operator(session, configuration, clock).RunAsync(ProjectOf(projectName, null, configuration), name, branchRef, parameters, preview, token)
                    ]),
                    preview));
            },
            cancellationToken));
        return command;
    }

    /// <summary>Each <c>name=value</c>; a name given twice is refused, since only one value can be sent.</summary>
    private static IReadOnlyDictionary<string, string> ReadParameters(string[] values)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string value in values)
        {
            int equals = value.IndexOf('=', StringComparison.Ordinal);
            string name = equals > 0 ? value[..equals].Trim() : string.Empty;
            if (name.Length == 0)
            {
                throw WriteException.Rejected("invalidParameter", $"--parameter '{value}' is not <name>=<value>.");
            }

            if (!parameters.TryAdd(name, value[(equals + 1)..]))
            {
                throw WriteException.Rejected("duplicateParameter", $"--parameter {name} is given twice.");
            }
        }

        return parameters;
    }

    private static Command CreateCancelCommand(WriteCommandContext context, TimeProvider clock)
    {
        Argument<string> reference = CreateRunArgument();
        var project = CreateProjectOption();
        var dryRun = new Option<bool>("--dry-run") { Description = "Show the run that would be cancelled, without cancelling it." };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var command = new Command("cancel", "Cancel a run that is queued or running. A finished run is left as it is.");
        command.Arguments.Add(reference);
        command.Options.Add(project);
        command.Options.Add(dryRun);
        command.Options.Add(config);
        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            PipelineKinds.RunCancel,
            parseResult,
            config,
            _ =>
            {
                AdoReference run = ParseRun(parseResult.GetValue(reference));
                string? projectName = ProjectOption(run, parseResult.GetValue(project));
                bool preview = parseResult.GetValue(dryRun);
                return Task.FromResult(new WriteTarget<PipelineRunDocument>(
                    run,
                    new RunQuery(run.Id, null),
                    async (session, configuration, token) => new WriteOutcome<PipelineRunDocument>(
                    [
                        await Operator(session, configuration, clock).CancelAsync(ProjectOf(projectName, run, configuration), run.Id, preview, token)
                    ]),
                    preview));
            },
            cancellationToken));
        return command;
    }

    private static Command CreateStageCommand(WriteCommandContext context, TimeProvider clock, string name, string kind, bool approve)
    {
        Argument<string> reference = CreateRunArgument();
        var stage = new Option<string?>("--stage") { Description = "The stage that waits for approval, by its name or identifier, for example 'Deploy to test'." };
        var body = new Option<string?>("--body") { Description = "A comment for the approval, which Azure DevOps keeps with it." };
        var project = CreateProjectOption();
        var dryRun = new Option<bool>("--dry-run") { Description = "Show what the stage waits for and who may approve it, without deciding." };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var command = new Command(
            name,
            approve
                ? "Approve the approval a stage of a run waits for, such as a deployment to test, as the token owner. A stage that waits for nothing is left alone."
                : "Reject the approval a stage of a run waits for, so the stage doesn't run. A stage that waits for nothing is left alone.");
        command.Arguments.Add(reference);
        foreach (Option option in new Option[] { stage, body, project, dryRun, config })
        {
            command.Options.Add(option);
        }

        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            kind,
            parseResult,
            config,
            _ =>
            {
                AdoReference run = ParseRun(parseResult.GetValue(reference));
                string stageName = Clean(parseResult.GetValue(stage)) ?? throw WriteException.Rejected("stageRequired", "--stage must name the stage that waits for approval.");
                string? comment = Clean(parseResult.GetValue(body));
                string? projectName = ProjectOption(run, parseResult.GetValue(project));
                bool preview = parseResult.GetValue(dryRun);
                return Task.FromResult(new WriteTarget<StageApprovalDocument>(
                    run,
                    new RunQuery(run.Id, stageName),
                    async (session, configuration, token) => new WriteOutcome<StageApprovalDocument>(
                    [
                        await Operator(session, configuration, clock).DecideAsync(ProjectOf(projectName, run, configuration), run.Id, stageName, approve, comment, preview, token, preview ? null : context.Plan?.ApprovalIds)
                    ]),
                    preview,
                    comment));
            },
            cancellationToken));
        return command;
    }

    private static PipelineOperator Operator(IAdoWriteSession session, AdoReadConfiguration configuration, TimeProvider clock) =>
        new(session.Pipelines, session.People, configuration.OrganizationUrl, clock);

    private static Option<string?> CreateProjectOption() => new("--project") { Description = "Project of the pipeline. Defaults to the project in the URL, else the configured project." };

    private static Argument<string> CreateRunArgument() => new("run") { Description = "Run (build) ID, or its Azure DevOps results URL with a buildId." };

    private static AdoReference ParseRun(string? value) =>
        AdoReferenceParser.ParseBuild(value)
        ?? throw WriteException.Rejected("invalidBuildId", "The run must be a positive build ID or an Azure DevOps build results URL with a buildId.");

    /// <summary>The project the run's URL names, unless --project names another, which is refused.</summary>
    private static string? ProjectOption(AdoReference run, string? project)
    {
        string? named = Clean(project);
        return run.Project is { } fromUrl && named is not null && !string.Equals(fromUrl, named, StringComparison.OrdinalIgnoreCase)
            ? throw WriteException.Rejected("projectMismatch", "The project in the URL differs from --project. Pass one project, or none, and let the URL decide.")
            : named ?? run.Project;
    }

    private static string ProjectOf(string? project, AdoReference? run, AdoReadConfiguration configuration) =>
        project ?? run?.Project ?? Clean(configuration.DefaultProject)
        ?? throw WriteException.Rejected("projectRequired", "No project given and none configured. Pass --project, or store one with 'ado-write config set --project <name>'.");

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record PipelineRunQuery(string Pipeline, string Branch, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Project);

internal sealed record RunQuery(int RunId, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Stage);
