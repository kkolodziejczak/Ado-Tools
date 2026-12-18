using System.CommandLine;
using AdoRead.AzureDevOps;
using AdoRead.Commands.Shared;
using AdoRead.Configuration;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoRead.Pipelines;
using AdoRead.Privacy;

namespace AdoRead.Commands;

/// <summary>Pipeline diagnosis: why a pull request's pipelines failed, and the failed tests of one build.</summary>
public static class PipelineModule
{
    private const int DefaultLogLines = 50;
    private const int MaxLogLines = 500;
    private const int DefaultTop = 100;
    private const int MaxTop = 1000;
    private const string LogLinesMessage = "The log line count must be between 1 and 500.";
    private const string ProjectConflictMessage =
        "The project in the URL differs from --project. Pass one project, or none, and let the URL decide.";

    public static CommandModule Definition { get; } = new(
        "pipeline",
        "List pipelines, their runs, deployment environments and the stages that wait for your approval, and explain why pipelines failed: failed steps, failed tests, messages and log tails.",
        Configure);

    public static IReadOnlyDictionary<Command, string> Configure(
        Command target,
        ToolCommandNames names,
        CommandServices services)
    {
        Command pullRequest = CreatePullRequestCommand(names, services);
        Command run = CreateRunCommand(names, services);
        Command tests = CreateTestsCommand(names, services);
        Command list = CreatePipelineListCommand(names, services);
        target.Subcommands.Add(list);
        target.Subcommands.Add(new Command("run", "Pipeline runs: the newest runs of a pipeline, the latest validation runs of a pull request, or one run.")
        {
            Subcommands = { pullRequest, run }
        });
        target.Subcommands.Add(new Command("test", "Test results of a pipeline run.") { Subcommands = { tests } });
        Command environmentList = PipelineDeploymentCommands.CreateEnvironmentListCommand(names, services);
        Command environmentShow = PipelineDeploymentCommands.CreateEnvironmentShowCommand(names, services);
        Command stageList = PipelineDeploymentCommands.CreateStageListCommand(names, services);
        target.Subcommands.Add(new Command("environment", "Deployment environments, such as dev and test, and what was deployed to them.")
        {
            Subcommands = { environmentList, environmentShow }
        });
        target.Subcommands.Add(new Command("stage", "Stages of pipeline runs that wait for your approval.") { Subcommands = { stageList } });
        return new Dictionary<Command, string>
        {
            [environmentList] = PipelineDeploymentCommands.EnvironmentListKind,
            [environmentShow] = PipelineDeploymentCommands.EnvironmentKind,
            [stageList] = PipelineDeploymentCommands.StageListKind,
            [list] = PipelineListKind,
            [pullRequest] = PipelineKinds.PullRequest,
            [run] = PipelineKinds.Run,
            [tests] = PipelineKinds.Tests
        };
    }

    private static Command CreatePullRequestCommand(ToolCommandNames names, CommandServices services)
    {
        var reference = new Option<string>("--pr")
        {
            Description = "Positive pull-request ID or Azure DevOps pull-request URL: the latest validation run of each pipeline for it, with why it failed."
        };
        var pipeline = new Option<string?>("--pipeline")
        {
            Description = @"Instead of --pr: the newest runs of this pipeline, by name, folder and name such as \Deploy\Web, or ID."
        };
        var branch = new Option<string?>("--branch")
        {
            Description = "With --pipeline: only runs of this branch, for example main or refs/heads/main."
        };
        var top = new Option<int>("--top")
        {
            Description = $"With --pipeline: at most this many runs, 1 to {MaxRunTop}. Default {DefaultRunTop}.",
            DefaultValueFactory = _ => DefaultRunTop
        };
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        var repository = new Option<string?>("--repository")
        {
            Description = "Repository name the pull request must belong to. Checked against the pull request."
        };
        Option<int?> logLines = CreateLogLinesOption();
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command(
            "list",
            "Show the latest validation run of each pipeline for a pull request (--pr), with why it failed, or the newest runs of one pipeline (--pipeline).");
        command.Options.Add(reference);
        command.Options.Add(pipeline);
        command.Options.Add(branch);
        command.Options.Add(top);
        command.Options.Add(project);
        command.Options.Add(repository);
        command.Options.Add(logLines);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction((parseResult, cancellationToken) => parseResult.GetResult(pipeline) is not null || parseResult.GetResult(reference) is null
            ? RunPipelineRunsAsync(
                services,
                names,
                parseResult.GetResult(reference) is null ? parseResult.GetValue(pipeline) : null,
                parseResult.GetResult(reference) is not null,
                parseResult.GetValue(branch),
                parseResult.GetValue(top),
                parseResult.GetValue(project),
                parseResult.GetValue(config),
                parseResult.GetValue(services.CompactOption),
                privacyOptions.Read(parseResult),
                cancellationToken)
            : RunPullRequestAsync(
            services,
            names,
            parseResult.GetValue(reference),
            parseResult.GetValue(project),
            parseResult.GetValue(repository),
            parseResult.GetValue(logLines),
            parseResult.GetValue(config),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            cancellationToken));
        return command;
    }

    public const string PipelineListKind = "pipelineList";
    public const string PipelineRunListKind = "pipelineRunList";
    private const int DefaultRunTop = 20;
    private const int MaxRunTop = 200;

    private static Command CreatePipelineListCommand(ToolCommandNames names, CommandServices services)
    {
        var context = new ReadCommandContext(services, names.Root);
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        var name = new Option<string?>("--name") { Description = "Only pipelines with this name, in any folder." };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("list", "List the pipelines of a project with their folders, to find the one to run or read.");
        command.Options.Add(project);
        command.Options.Add(name);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction((parseResult, cancellationToken) => context.RunAsync(
            PipelineListKind,
            parseResult.GetValue(config),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            async (session, configuration, privacy, token) =>
            {
                string projectName = context.RequireProject(parseResult.GetValue(project), configuration);
                string? only = string.IsNullOrWhiteSpace(parseResult.GetValue(name)) ? null : parseResult.GetValue(name)!.Trim();
                return await ServiceRead.RunAsync<PipelineDocument>(
                    PipelineListKind,
                    new PipelineListQuery(configuration.OrganizationUrl, projectName, only),
                    privacy,
                    PipelineScopes,
                    async () =>
                    {
                        // Azure DevOps reads the name as a pattern; --name means that name exactly.
                        IReadOnlyList<PipelineDocument> pipelines = [.. (await session.PipelineCatalog.GetPipelinesAsync(projectName, only, token))
                            .Where(pipeline => only is null || string.Equals(pipeline.Name, only, StringComparison.OrdinalIgnoreCase))];
                        return (pipelines, pipelines.Count > 0 ? "success" : "notFound", []);
                    },
                    services);
            },
            cancellationToken));
        return command;
    }

    private const string PipelineScopes = "Build (Read)";

    /// <summary>
    /// The newest runs of one pipeline, found by ID, name, or folder and name; a name two folders share is
    /// refused. Azure DevOps reads the name as a pattern, so only a pipeline with exactly that name counts.
    /// </summary>
    private static async Task<int> RunPipelineRunsAsync(
        CommandServices services,
        ToolCommandNames names,
        string? pipeline,
        bool withPullRequest,
        string? branch,
        int top,
        string? project,
        string? configPath,
        bool compact,
        PrivacyRequest privacy,
        CancellationToken cancellationToken)
    {
        var context = new ReadCommandContext(services, names.Root);
        string? wanted = pipeline?.Trim().Trim('\\') is { Length: > 0 } named ? named : null;
        (string Code, string Message)? invalid =
            withPullRequest ? ("conflictingOptions", "Give --pr or --pipeline, not both.")
            : wanted is null ? ("pipelineRequired", "Give --pr for a pull request's validation runs, or --pipeline for the runs of one pipeline.")
            : top is < 1 or > MaxRunTop ? ("invalidTop", $"--top must be between 1 and {MaxRunTop}.")
            : null;
        if (invalid is { } error)
        {
            return await context.RejectAsync(PipelineRunListKind, error.Code, error.Message, compact, cancellationToken);
        }

        string? branchRef = string.IsNullOrWhiteSpace(branch) ? null
            : branch.Trim().StartsWith("refs/", StringComparison.Ordinal) ? branch.Trim()
            : $"refs/heads/{branch.Trim()}";
        return await context.RunAsync(
            PipelineRunListKind,
            configPath,
            compact,
            privacy,
            async (session, configuration, effective, token) =>
            {
                string projectName = context.RequireProject(project, configuration);
                string name = wanted![(wanted!.LastIndexOf('\\') + 1)..];
                var query = new PipelineRunListQuery(configuration.OrganizationUrl, projectName, wanted, branchRef, top);
                return await ServiceRead.RunAsync<PipelineRunEntry>(
                    PipelineRunListKind,
                    query,
                    effective,
                    PipelineScopes,
                    async () =>
                    {
                        bool byId = int.TryParse(wanted, out int id);
                        IReadOnlyList<PipelineDocument> found = byId
                            ? [new PipelineDocument(id, wanted, "\\", projectName, null)]
                            : await session.PipelineCatalog.GetPipelinesAsync(projectName, name, token);
                        PipelineDocument[] matches = byId ? [.. found]
                            : wanted.Contains('\\', StringComparison.Ordinal)
                                ? [.. found.Where(candidate => string.Equals($"{candidate.Folder.Trim('\\')}\\{candidate.Name}".Trim('\\'), wanted, StringComparison.OrdinalIgnoreCase))]
                                : [.. found.Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))];
                        if (matches.Length != 1)
                        {
                            SearchError problem = matches.Length == 0
                                ? new SearchError("command", projectName, "pipelineNotFound", $"Project {projectName} has no pipeline '{pipeline}'. 'pipeline list' shows them.", false)
                                : new SearchError("command", projectName, "pipelineAmbiguous", $"{matches.Length} pipelines are named '{pipeline}', in {string.Join(", ", matches.Select(match => match.Folder))}. Name one by folder and name, or by ID.", false);
                            return ([], matches.Length == 0 ? "notFound" : "error", [problem]);
                        }

                        IReadOnlyList<PipelineRunEntry> runs = await session.PipelineCatalog.GetRunsAsync(projectName, matches[0].Id, branchRef, top, token);
                        return (runs, "success", []);
                    },
                    services);
            },
            cancellationToken);
    }

    private sealed record PipelineListQuery(
        Uri OrganizationUrl,
        string Project,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Name);

    private sealed record PipelineRunListQuery(
        Uri OrganizationUrl,
        string Project,
        string Pipeline,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Branch,
        int Top);

    private static Command CreateRunCommand(ToolCommandNames names, CommandServices services)
    {
        var reference = new Argument<string>("id-or-url")
        {
            Description = "Positive build ID or Azure DevOps build results URL (.../_build/results?buildId=N)."
        };
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        Option<int?> logLines = CreateLogLinesOption();
        var step = new Option<string?>("--step")
        {
            Description = "Return the log tail of the steps with this name, ignoring case, even when they succeeded."
        };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command(
            "show",
            "Diagnose one pipeline run: the timing of every step and test run, failed steps, failed tests, messages and log tails.");
        command.Arguments.Add(reference);
        command.Options.Add(project);
        command.Options.Add(logLines);
        command.Options.Add(step);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction((parseResult, cancellationToken) => RunBuildAsync(
            services,
            names,
            parseResult.GetValue(reference),
            parseResult.GetValue(project),
            parseResult.GetValue(logLines),
            parseResult.GetValue(step),
            parseResult.GetValue(config),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            cancellationToken));
        return command;
    }

    private static Command CreateTestsCommand(ToolCommandNames names, CommandServices services)
    {
        var reference = new Option<string>("--run")
        {
            Description = "Positive build ID or Azure DevOps build results URL (.../_build/results?buildId=N).",
            Required = true
        };
        Option<string?> project = ReadCommandContext.CreateProjectOption();
        var outcome = new Option<string?>("--outcome")
        {
            Description = "failed (default) or all test results of the build."
        };
        var top = new Option<int?>("--top")
        {
            Description = $"Maximum number of test results. Default {DefaultTop}, maximum {MaxTop}."
        };
        var testRun = new Option<int?>("--test-run")
        {
            Description = "Only the results of this test run of the build (an id from testRuns of pipeline run show)."
        };
        var skip = new Option<int?>("--skip")
        {
            Description = "Results of the test run to skip before the first one returned, to page past --top. Needs --test-run."
        };
        Option<string?> config = ReadCommandContext.CreateConfigOption();
        var privacyOptions = new PrivacyRequestOptions();
        var command = new Command("list", "List the test results of a build, with their messages and stack traces.");
        command.Options.Add(reference);
        command.Options.Add(project);
        command.Options.Add(outcome);
        command.Options.Add(top);
        command.Options.Add(testRun);
        command.Options.Add(skip);
        command.Options.Add(config);
        privacyOptions.AddTo(command);
        command.SetAction((parseResult, cancellationToken) => RunTestsAsync(
            services,
            names,
            parseResult.GetValue(reference),
            parseResult.GetValue(project),
            parseResult.GetValue(outcome),
            parseResult.GetValue(top),
            new TestPage(parseResult.GetValue(testRun), parseResult.GetValue(skip)),
            parseResult.GetValue(config),
            parseResult.GetValue(services.CompactOption),
            privacyOptions.Read(parseResult),
            cancellationToken));
        return command;
    }

    private static Option<int?> CreateLogLinesOption() => new("--log-lines")
    {
        Description = $"Last log lines to return per failed task, or per step named by --step. Default {DefaultLogLines}, range 1 to {MaxLogLines}."
    };

    private static async Task<int> RunPullRequestAsync(
        CommandServices services,
        ToolCommandNames names,
        string? value,
        string? projectOption,
        string? repository,
        int? logLines,
        string? configPath,
        bool compact,
        PrivacyRequest privacy,
        CancellationToken cancellationToken)
    {
        AdoReference? reference = AdoReferenceParser.ParsePullRequest(value);
        if (reference is null)
        {
            return await WriteErrorAsync(
                services,
                PipelineKinds.PullRequest,
                "invalidPullRequestId",
                "The pull-request reference must be a positive integer or an Azure DevOps pull-request URL.",
                compact,
                cancellationToken);
        }

        if (!IsValidLogLines(logLines))
        {
            return await WriteErrorAsync(services, PipelineKinds.PullRequest, "invalidLogLines", LogLinesMessage, compact, cancellationToken);
        }

        if (ProjectConflict(reference, projectOption))
        {
            return await WriteErrorAsync(services, PipelineKinds.PullRequest, "projectMismatch", ProjectConflictMessage, compact, cancellationToken);
        }

        var request = new ReadRequest(configPath, compact, privacy, reference, reference.Project ?? projectOption);
        return await RunAsync(
            services,
            names,
            PipelineKinds.PullRequest,
            request,
            (scope, token) => scope.Reader.ReadPullRequestAsync(
                new PullRequestPipelinesQuery(
                    reference.Id,
                    scope.OrganizationUrl,
                    scope.Project,
                    repository,
                    logLines ?? DefaultLogLines),
                token),
            cancellationToken);
    }

    private static async Task<int> RunBuildAsync(
        CommandServices services,
        ToolCommandNames names,
        string? value,
        string? projectOption,
        int? logLines,
        string? step,
        string? configPath,
        bool compact,
        PrivacyRequest privacy,
        CancellationToken cancellationToken)
    {
        AdoReference? reference = AdoReferenceParser.ParseBuild(value);
        if (reference is null)
        {
            return await WriteErrorAsync(
                services,
                PipelineKinds.Run,
                "invalidBuildId",
                "The build reference must be a positive integer or an Azure DevOps build results URL with a buildId.",
                compact,
                cancellationToken);
        }

        if (!IsValidLogLines(logLines))
        {
            return await WriteErrorAsync(services, PipelineKinds.Run, "invalidLogLines", LogLinesMessage, compact, cancellationToken);
        }

        string? stepName = step?.Trim();
        if (stepName is "")
        {
            return await WriteErrorAsync(services, PipelineKinds.Run, "invalidStep", "The step name must not be blank.", compact, cancellationToken);
        }

        if (ProjectConflict(reference, projectOption))
        {
            return await WriteErrorAsync(services, PipelineKinds.Run, "projectMismatch", ProjectConflictMessage, compact, cancellationToken);
        }

        var request = new ReadRequest(configPath, compact, privacy, reference, reference.Project ?? projectOption);
        return await RunAsync(
            services,
            names,
            PipelineKinds.Run,
            request,
            (scope, token) => scope.Reader.ReadBuildAsync(
                new PipelineRunQuery(reference.Id, scope.OrganizationUrl, scope.Project, logLines ?? DefaultLogLines, stepName),
                token),
            cancellationToken);
    }

    private static async Task<int> RunTestsAsync(
        CommandServices services,
        ToolCommandNames names,
        string? value,
        string? projectOption,
        string? outcome,
        int? top,
        TestPage page,
        string? configPath,
        bool compact,
        PrivacyRequest privacy,
        CancellationToken cancellationToken)
    {
        AdoReference? reference = AdoReferenceParser.ParseBuild(value);
        if (reference is null)
        {
            return await WriteErrorAsync(
                services,
                PipelineKinds.Tests,
                "invalidBuildId",
                "The build reference must be a positive integer or an Azure DevOps build results URL with a buildId.",
                compact,
                cancellationToken);
        }

        string normalizedOutcome = outcome?.Trim().ToLowerInvariant() ?? "failed";
        if (normalizedOutcome is not ("failed" or "all"))
        {
            return await WriteErrorAsync(services, PipelineKinds.Tests, "invalidOutcome", "The outcome must be failed or all.", compact, cancellationToken);
        }

        if ((top ?? DefaultTop) is < 1 or > MaxTop)
        {
            return await WriteErrorAsync(
                services,
                PipelineKinds.Tests,
                "invalidTop",
                $"The test result limit must be between 1 and {MaxTop}.",
                compact,
                cancellationToken);
        }

        if (page.Problem() is { } problem)
        {
            return await WriteErrorAsync(services, PipelineKinds.Tests, problem.Code, problem.Message, compact, cancellationToken);
        }

        if (ProjectConflict(reference, projectOption))
        {
            return await WriteErrorAsync(services, PipelineKinds.Tests, "projectMismatch", ProjectConflictMessage, compact, cancellationToken);
        }

        var request = new ReadRequest(configPath, compact, privacy, reference, reference.Project ?? projectOption);
        return await RunAsync(
            services,
            names,
            PipelineKinds.Tests,
            request,
            (scope, token) => scope.Reader.ReadTestsAsync(
                new PipelineTestsQuery(
                    reference.Id,
                    scope.OrganizationUrl,
                    scope.Project,
                    normalizedOutcome,
                    top ?? DefaultTop,
                    page.TestRunId,
                    page.Skip ?? 0),
                token),
            cancellationToken);
    }

    /// <summary>
    /// Runs one read in the order every read command uses: configuration, organization match, privacy,
    /// token, then one session. Only the expected failures become envelopes; each keeps its exit code.
    /// </summary>
    private static async Task<int> RunAsync<T>(
        CommandServices services,
        ToolCommandNames names,
        string kind,
        ReadRequest request,
        Func<ReadScope, CancellationToken, Task<SearchEnvelope<T>>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            AdoReadConfiguration configuration = await services.ConfigurationStore.LoadAsync(request.ConfigPath, cancellationToken);
            if (request.Reference is not null && !request.Reference.IsFor(configuration.OrganizationUrl))
            {
                return await WriteErrorAsync(
                    services,
                    kind,
                    "organizationMismatch",
                    "The URL belongs to a different organization than the configured organization.",
                    request.Compact,
                    cancellationToken);
            }

            EffectivePrivacy privacy = services.Privacy.Require(configuration.OrganizationUrl, request.Privacy);
            string project = new ReadCommandContext(services, names).RequireProject(request.Project, configuration);
            string pat = services.PatProvider.GetRequiredPat(configuration.OrganizationUrl);
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestTimeout.CancelAfter(configuration.RequestTimeout);
            await using IAdoSession session = services.SessionFactory.Create(configuration.OrganizationUrl, pat);
            var scope = new ReadScope(
                new PipelineReader(
                    session.Projects,
                    session.PullRequests,
                    session.Pipelines,
                    configuration.OrganizationUrl,
                    services.TimeProvider,
                    privacy),
                configuration.OrganizationUrl,
                project);
            SearchEnvelope<T> envelope = await read(scope, requestTimeout.Token);
            cancellationToken.ThrowIfCancellationRequested();
            await services.JsonOutput.WriteAsync(envelope, request.Compact, cancellationToken);
            return ExitCodes.FromStatus(envelope.Status);
        }
        catch (ConfigurationException exception)
        {
            return await WriteErrorAsync(
                services,
                kind,
                exception.Code,
                exception.Message,
                request.Compact,
                cancellationToken,
                scope: "configuration");
        }
        catch (PrivacyException exception)
        {
            return await WriteErrorAsync(
                services,
                kind,
                exception.Code,
                exception.Message,
                request.Compact,
                cancellationToken,
                scope: "privacy");
        }
        catch (CredentialException exception)
        {
            return await WriteErrorAsync(
                services,
                kind,
                exception.Code,
                exception.Message,
                request.Compact,
                cancellationToken,
                scope: "authentication",
                exitCode: ExitCodes.Error);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await WriteErrorAsync(
                services,
                kind,
                "timeout",
                "The Azure DevOps request timed out.",
                request.Compact,
                CancellationToken.None,
                scope: "azureDevOps",
                exitCode: ExitCodes.Error,
                transient: true);
        }
    }

    private static bool IsValidLogLines(int? logLines) => logLines is null or >= 1 and <= MaxLogLines;

    private static bool ProjectConflict(AdoReference reference, string? projectOption) =>
        reference.Project is not null
        && projectOption is not null
        && !string.Equals(reference.Project, projectOption, StringComparison.OrdinalIgnoreCase);

    private static async Task<int> WriteErrorAsync(
        CommandServices services,
        string kind,
        string code,
        string message,
        bool compact,
        CancellationToken cancellationToken,
        string scope = "command",
        int exitCode = ExitCodes.InvalidInputOrConfiguration,
        bool transient = false)
    {
        SearchEnvelope<object> envelope = SearchEnvelopeFactory.Error(
            kind,
            [new SearchError(scope, null, code, message, transient)],
            services.TimeProvider.GetUtcNow());
        await services.JsonOutput.WriteAsync(envelope, compact, cancellationToken);
        return exitCode;
    }

    /// <summary>Which test run to read and where in it to start. Skipping needs one run, because runs are read in turn.</summary>
    private sealed record TestPage(int? TestRunId, int? Skip)
    {
        public (string Code, string Message)? Problem() => this switch
        {
            { TestRunId: < 1 } => ("invalidTestRunId", "The test run ID must be a positive integer."),
            { Skip: < 0 } => ("invalidSkip", "The skip count must be zero or more."),
            { Skip: not null, TestRunId: null } => ("skipNeedsTestRun", "--skip pages through one test run. Pass --test-run too."),
            _ => null
        };
    }

    private sealed record ReadRequest(
        string? ConfigPath,
        bool Compact,
        PrivacyRequest Privacy,
        AdoReference? Reference,
        string? Project);

    /// <summary>What a read command needs once configuration, privacy and the session are in place.</summary>
    private sealed record ReadScope(PipelineReader Reader, Uri OrganizationUrl, string Project);
}
