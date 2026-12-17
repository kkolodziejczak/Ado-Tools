using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.Build.WebApi;

namespace AdoWrite.UnitTests.Commands;

/// <summary><c>pipeline run create|cancel</c> and <c>pipeline stage approve|reject</c>, driven through the CLI as an agent calls them.</summary>
public sealed class PipelineToolTests
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly FakeWriteSessionFactory _factory;

    public PipelineToolTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
    }

    private FakePipelineClient Pipelines => _session.FakePipelines;

    [Fact]
    public async Task RunCreate_StartsThePipelineOnTheBranchWithItsParameters()
    {
        int exitCode = await Run("pipeline", "run", "create", "Deploy Web", "--branch", "main", "--parameter", "environment=test", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.Success, exitCode);
        (int pipelineId, string branch, IReadOnlyDictionary<string, string> parameters) = Assert.Single(Pipelines.Started);
        Assert.Equal((31, "refs/heads/main"), (pipelineId, branch));
        Assert.Equal("test", parameters["environment"]);
        Assert.Equal("pipelineRunCreate", Envelope().GetProperty("kind").GetString());
        JsonElement result = Result();
        Assert.Equal("queued", result.GetProperty("outcome").GetString());
        Assert.Equal(@"\Deploy\Deploy Web", result.GetProperty("pipeline").GetString());
        Assert.Equal(9101, result.GetProperty("runId").GetInt32());
    }

    [Fact]
    public async Task RunCreate_AgainWithinMinutes_ReturnsTheRunItStarted()
    {
        await Run("pipeline", "run", "create", "31", "--branch", "main", "--parameter", "environment=test", "--project", Fabricated.Project);
        _output.GetStringBuilder().Clear();

        int exitCode = await Run("pipeline", "run", "create", "31", "--branch", "main", "--parameter", "environment=test", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Single(Pipelines.Started);
        Assert.Equal("existing", Result().GetProperty("outcome").GetString());
        Assert.Contains("no other run was started", Result().GetProperty("notice").GetString());
    }

    [Fact]
    public async Task RunCreate_WithOtherParametersThanARecentRun_StartsAnother()
    {
        await Run("pipeline", "run", "create", "31", "--branch", "main", "--parameter", "environment=test", "--project", Fabricated.Project);
        _output.GetStringBuilder().Clear();

        int exitCode = await Run("pipeline", "run", "create", "31", "--branch", "main", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(2, Pipelines.Started.Count);
        Assert.Equal("queued", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task RunCreate_DryRunLetsAzureDevOpsCheckItAndStartsNothing()
    {
        int exitCode = await Run("pipeline", "run", "create", "Deploy Web", "--branch", "main", "--dry-run", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Single(Pipelines.Previews);
        Assert.Empty(Pipelines.Started);
        Assert.Equal("preview", Result().GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("pipelineNotFound", "Nope")]
    [InlineData("invalidParameter", "Deploy Web", "--parameter", "=dev")]
    [InlineData("duplicateParameter", "Deploy Web", "--parameter", "a=1", "--parameter", "a=2")]
    [InlineData("branchRequired", "Deploy Web", "--branch", " ")]
    public async Task RunCreate_RefusesWhatItCantStart(string code, params string[] args)
    {
        string[] branch = args.Contains("--branch") ? [] : ["--branch", "main"];
        int exitCode = await Run(["pipeline", "run", "create", .. args, .. branch, "--project", Fabricated.Project]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Pipelines.Started);
    }

    [Fact]
    public async Task RunCancel_CancelsARunningRunAndLeavesAFinishedOneAlone()
    {
        Assert.Equal(ExitCodes.Success, await Run("pipeline", "run", "cancel", $"{FakePipelineClient.RunId}", "--project", Fabricated.Project));
        Assert.Equal([FakePipelineClient.RunId], Pipelines.Cancelled);
        Assert.Equal("cancelled", Result().GetProperty("outcome").GetString());
        Assert.Equal("inprogress", Result().GetProperty("previousStatus").GetString());

        Pipelines.Runs[0] = Pipelines.Runs[0] with { Status = BuildStatus.Completed, Result = BuildResult.Succeeded };
        _output.GetStringBuilder().Clear();
        Assert.Equal(ExitCodes.Success, await Run("pipeline", "run", "cancel", $"{FakePipelineClient.RunId}", "--project", Fabricated.Project));
        Assert.Single(Pipelines.Cancelled);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task StageApprove_ApprovesWhatTheStageWaitsForWithTheComment()
    {
        int exitCode = await Run("pipeline", "stage", "approve", $"{FakePipelineClient.RunId}", "--stage", "deploy to TEST", "--body", "Dev smoke tests passed.", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal([(FakePipelineClient.ApprovalId, true, "Dev smoke tests passed.")], Pipelines.Decisions);
        JsonElement result = Result();
        Assert.Equal("approved", result.GetProperty("outcome").GetString());
        Assert.Equal("Deploy to test", result.GetProperty("stage").GetString());
        Assert.Equal("Check the dev smoke tests first.", result.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task StageReject_OfADecidedStage_ChangesNothing()
    {
        Pipelines.Approvals[FakePipelineClient.ApprovalId] = Pipelines.Approvals[FakePipelineClient.ApprovalId] with { Status = "approved" };

        int exitCode = await Run("pipeline", "stage", "reject", $"{FakePipelineClient.RunId}", "--stage", "deploy_test", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Pipelines.Decisions);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("stageNotFound", "Deploy to prod")]
    public async Task Stage_ThatTheRunDoesNotHave_IsRefused(string code, string stage)
    {
        int exitCode = await Run("pipeline", "stage", "approve", $"{FakePipelineClient.RunId}", "--stage", stage, "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Stage_WithoutAnApproval_IsRefused()
    {
        Pipelines.Timeline.RemoveAll(entry => entry.Type == "Checkpoint.Approval");

        int exitCode = await Run("pipeline", "stage", "approve", $"{FakePipelineClient.RunId}", "--stage", "Deploy to test", "--project", Fabricated.Project);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("noApprovalPending", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    private Task<int> Run(params string[] args) =>
        new ToolComposition(
                new FixedConfigurationStore(),
                new JsonOutput(_output),
                TimeProvider.System,
                credentialVault: _vault,
                toolKind: ToolKind.Write)
            .CreateUmbrella("ado-write", [PipelineWriteModule.Create(_factory, WriteApproval.Granted)])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);

    private JsonElement Envelope() => JsonDocument.Parse(_output.ToString()).RootElement;

    private JsonElement Result() => Envelope().GetProperty("results")[0];
}
