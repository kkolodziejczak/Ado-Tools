using System.CommandLine;
using AdoRead.AzureDevOps;
using AdoRead.Commands.Shared;
using AdoRead.Output;
using AdoRead.Privacy;

namespace AdoRead.Commands;

/// <summary>
/// Where pipelines deployed and what waits for you: <c>pipeline environment list|show</c> and
/// <c>pipeline stage list --approver me</c>.
/// </summary>
internal static class PipelineDeploymentCommands
{
    public const string EnvironmentListKind = "pipelineEnvironmentList";
    public const string EnvironmentKind = "pipelineEnvironment";
    public const string StageListKind = "pipelineStageList";

    private const int DefaultDeployments = 20;
    private const int MaxDeployments = 200;
    private const string EnvironmentScopes = "Environment (Read & manage) and Build (Read)";
    private const string ApprovalScopes = "Build (Read)";

    public static Command CreateEnvironmentListCommand(ToolCommandNames names, CommandServices services)
    {
        var context = new ReadCommandContext(services, names.Root);
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("list", "List the deployment environments of a project, such as dev and test, each with its newest deployment: pipeline, run, stage, result, branch and commit.");
        command.Options.Add(project);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            EnvironmentListKind,
            parseResult.GetValue(config),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            async (session, configuration, privacy, token) =>
            {
                string projectName = context.RequireProject(parseResult.GetValue(project), configuration);
                var query = new EnvironmentListQuery(configuration.OrganizationUrl, projectName);
                return await ReadAsync<PipelineEnvironmentEntry>(
                    EnvironmentListKind,
                    query,
                    privacy,
                    EnvironmentScopes,
                    async () =>
                    {
                        IReadOnlyList<PipelineEnvironmentEntry> environments = await session.PipelineCatalog.GetEnvironmentsAsync(projectName, token);
                        return (environments, environments.Count > 0 ? "success" : "notFound", []);
                    },
                    services);
            },
            cancellationToken));
        return command;
    }

    public static Command CreateEnvironmentShowCommand(ToolCommandNames names, CommandServices services)
    {
        var context = new ReadCommandContext(services, names.Root);
        var environment = new Argument<string>("id-or-name") { Description = "The environment's ID or name, such as test." };
        var top = new Option<int>("--top")
        {
            Description = $"At most this many of its newest deployments, 1 to {MaxDeployments}. Default {DefaultDeployments}.",
            DefaultValueFactory = _ => DefaultDeployments
        };
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("show", "Show one deployment environment with its newest deployments: what is deployed there, from which run, branch and commit.");
        command.Arguments.Add(environment);
        command.Options.Add(top);
        command.Options.Add(project);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            bool compact = parseResult.GetValue(services.CompactOption);
            string wanted = parseResult.GetValue(environment)?.Trim() ?? string.Empty;
            int count = parseResult.GetValue(top);
            (string Code, string Message)? invalid =
                wanted.Length == 0 ? ("environmentRequired", "Name the environment by ID or name; 'pipeline environment list' shows them.")
                : count is < 1 or > MaxDeployments ? ("invalidTop", $"--top must be between 1 and {MaxDeployments}.")
                : null;
            if (invalid is { } error)
            {
                return await context.RejectAsync(EnvironmentKind, error.Code, error.Message, compact, cancellationToken);
            }

            return await context.RunAsync(
                EnvironmentKind,
                parseResult.GetValue(config),
                compact,
                privacyOptions.Read(parseResult),
                async (session, configuration, privacy, token) =>
                {
                    string projectName = context.RequireProject(parseResult.GetValue(project), configuration);
                    var query = new EnvironmentQuery(configuration.OrganizationUrl, projectName, wanted, count);
                    return await ReadAsync<PipelineEnvironmentDocument>(
                        EnvironmentKind,
                        query,
                        privacy,
                        EnvironmentScopes,
                        async () => await session.PipelineCatalog.GetEnvironmentAsync(projectName, wanted, count, token) is { } found
                            ? ([found], "success", [])
                            : ([], "notFound", [new SearchError("command", projectName, "environmentNotFound", $"Project {projectName} has no environment '{wanted}'. 'pipeline environment list' shows them.", false)]),
                        services);
                },
                cancellationToken);
        });
        return command;
    }

    public static Command CreateStageListCommand(ToolCommandNames names, CommandServices services)
    {
        var context = new ReadCommandContext(services, names.Root);
        var approver = new Option<string?>("--approver")
        {
            Description = "'me': only the stages that wait for your approval, the longest waiting first. Approve one with 'ado-write pipeline stage approve <run> --stage <name>'."
        };
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("list", "List the stages of a project's pipeline runs that wait for your approval, such as a deploy to test.");
        command.Options.Add(approver);
        command.Options.Add(project);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            bool compact = parseResult.GetValue(services.CompactOption);
            string? who = parseResult.GetValue(approver)?.Trim();
            if (!string.Equals(who, "me", StringComparison.OrdinalIgnoreCase))
            {
                return await context.RejectAsync(
                    StageListKind,
                    who is null ? "approverRequired" : "invalidApprover",
                    "Pass --approver me: the stages that wait for your approval.",
                    compact,
                    cancellationToken);
            }

            return await context.RunAsync(
                StageListKind,
                parseResult.GetValue(config),
                compact,
                privacyOptions.Read(parseResult),
                async (session, configuration, privacy, token) =>
                {
                    string projectName = context.RequireProject(parseResult.GetValue(project), configuration);
                    var query = new StageListQuery(configuration.OrganizationUrl, projectName, "me");
                    return await ReadAsync<PendingStageApprovalEntry>(
                        StageListKind,
                        query,
                        privacy,
                        ApprovalScopes,
                        async () =>
                        {
                            Guid me = await session.GetTokenOwnerIdAsync(token);
                            IReadOnlyList<PendingStageApprovalEntry> waiting = await session.PipelineCatalog.GetApprovalsWaitingForAsync(projectName, me, token);
                            return (waiting, "success", []);
                        },
                        services);
                },
                cancellationToken);
        });
        return command;
    }

    /// <summary>One read, its Azure DevOps failure turned into the envelope's error with the scopes the command needs.</summary>
    private static async Task<SearchEnvelope<T>> ReadAsync<T>(
        string kind,
        object query,
        EffectivePrivacy privacy,
        string scopes,
        Func<Task<(IReadOnlyList<T> Results, string Status, IReadOnlyList<SearchError> Errors)>> read,
        CommandServices services)
    {
        IReadOnlyList<T> results;
        string status;
        IReadOnlyList<SearchError> errors;
        try
        {
            (results, status, errors) = await read();
        }
        catch (PullRequestSourceException exception)
        {
            (results, status, errors) = ([], "error", [new SearchError("azureDevOps", null, exception.Code, exception.Message, exception.Transient)]);
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception) && exception is not TaskCanceledException)
        {
            (string code, string message, bool transient) = AdoReadExceptionTranslator.Describe(exception, scopes);
            (results, status, errors) = ([], code == "notFound" ? "notFound" : "error", [new SearchError("azureDevOps", null, code, message, transient)]);
        }

        return PrivacyEnvelopes.Describe(
            new SearchEnvelope<T>("1.0", kind, status, query, services.TimeProvider.GetUtcNow(), results, errors),
            privacy,
            []);
    }

    private sealed record EnvironmentListQuery(Uri OrganizationUrl, string Project);

    private sealed record EnvironmentQuery(Uri OrganizationUrl, string Project, string Environment, int Top);

    private sealed record StageListQuery(Uri OrganizationUrl, string Project, string Approver);
}
