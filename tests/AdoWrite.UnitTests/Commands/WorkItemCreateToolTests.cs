using System.Net;
using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.AzureDevOps;
using AdoWrite.Commands;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.WebApi;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace AdoWrite.UnitTests.Commands;

/// <summary><c>work-item create</c>, driven through the CLI as an agent calls it.</summary>
public sealed class WorkItemCreateToolTests
{
    private readonly FakeWriteSession _session = new();
    private readonly FixedConfigurationStore _configuration = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly SteppedClock _clock = new();
    private readonly FakeWriteSessionFactory _factory;

    public WorkItemCreateToolTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        _session.FakePeople.SignedIn = Fabricated.Author with { Account = "author@example.com" };
    }

    private FakeWorkItemEditClient Edits => _session.FakeWorkItemEdits;

    [Fact]
    public async Task Create_CreatesTheTypeWithItsTitleAndAMarkdownDescriptionEndingInTheMarker()
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "Retry failed payments", "--body", "Retry once.");

        Assert.Equal(ExitCodes.Success, exitCode);
        (string project, string type, JsonPatchDocument patch, bool validateOnly) = Assert.Single(Edits.Creates);
        Assert.Equal((Fabricated.Project, "Task", false), (project, type, validateOnly));
        Assert.Equal("Retry failed payments", Value(patch, "/fields/System.Title"));
        string body = (string)Value(patch, "/fields/System.Description")!;
        Assert.StartsWith("Retry once.\n\n<!-- ado-write:", body, StringComparison.Ordinal);
        Assert.Equal("Markdown", Value(patch, "/multilineFieldsFormat/System.Description"));
        Assert.Equal("workItemCreate", Envelope().GetProperty("kind").GetString());
        JsonElement result = Result();
        Assert.Equal("created", result.GetProperty("outcome").GetString());
        Assert.Equal(FakeWorkItemEditClient.CreatedId, result.GetProperty("workItemId").GetInt32());
        Assert.Equal("System.Description", result.GetProperty("bodyField").GetString());
        Assert.True(result.GetProperty("markerKept").GetBoolean());
        Assert.Equal($"https://dev.azure.com/fabricated/Fabricated%20App/_workitems/edit/{FakeWorkItemEditClient.CreatedId}", result.GetProperty("url").GetString());
        Assert.Equal(Fabricated.Author.DisplayName, result.GetProperty("actingAs").GetString());
        Assert.False(result.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task Create_PutsABugsBodyInReproSteps()
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "bug", "--title", "Login fails", "--body", "1. Open the app");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonPatchDocument patch = Edits.Creates.Single().Patch;
        Assert.StartsWith("1. Open the app", (string)Value(patch, "/fields/Microsoft.VSTS.TCM.ReproSteps")!, StringComparison.Ordinal);
        Assert.Null(Value(patch, "/fields/System.Description"));
        Assert.Equal("Markdown", Value(patch, "/multilineFieldsFormat/Microsoft.VSTS.TCM.ReproSteps"));
        Assert.Equal("Bug", Result().GetProperty("type").GetString());
        Assert.Equal("Microsoft.VSTS.TCM.ReproSteps", Result().GetProperty("bodyField").GetString());
    }

    [Fact]
    public async Task Create_AddsADefectUnderAUserStoryWithItsLinksPeopleAndPlanning()
    {
        Edits.Items[55] = FakeWorkItemEditClient.Item(55, ("System.Title", "Pay by card"));

        int exitCode = await Run(
            "work-item", "create", "--project", Fabricated.Project, "--type", "Defect", "--title", "Card declined", "--parent", "55",
            "--pr", Fabricated.PullRequestId.ToString(), "--tag", "payments", "--tag", "regression", "--assignee", "me",
            "--sprint", "Sprint 13", "--area", @"Fabricated App\Checkout", "--state", "Active", "--agent", "Claude Opus 5.5");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonPatchDocument patch = Edits.Creates.Single().Patch;
        Assert.Equal("author@example.com", Value(patch, "/fields/System.AssignedTo"));
        Assert.Equal(@"Fabricated App\Sprint 13", Value(patch, "/fields/System.IterationPath"));
        Assert.Equal(@"Fabricated App\Checkout", Value(patch, "/fields/System.AreaPath"));
        Assert.Equal("payments; regression", Value(patch, "/fields/System.Tags"));
        Assert.Equal("Active", Value(patch, "/fields/System.State"));
        Assert.Contains($"Created by Claude Opus 5.5 on behalf of {Fabricated.Author.DisplayName}", (string)Value(patch, "/fields/System.Description")!, StringComparison.Ordinal);
        WorkItemRelation[] relations = [.. patch.Where(operation => operation.Path == "/relations/-").Select(operation => (WorkItemRelation)operation.Value)];
        Assert.Equal(["System.LinkTypes.Hierarchy-Reverse", "ArtifactLink"], relations.Select(relation => relation.Rel));
        Assert.Equal("https://dev.azure.com/fabricated/_apis/wit/workItems/55", relations[0].Url);
        Assert.Equal($"vstfs:///Git/PullRequestId/{Fabricated.ProjectId}%2F{Fabricated.RepositoryId}%2F{Fabricated.PullRequestId}", relations[1].Url);
        JsonElement result = Result();
        Assert.Equal(55, result.GetProperty("parentId").GetInt32());
        Assert.Equal([Fabricated.PullRequestId], result.GetProperty("pullRequests").EnumerateArray().Select(id => id.GetInt32()));
        Assert.Equal(Fabricated.Author.Id, result.GetProperty("assignedTo").GetProperty("id").GetGuid());
        Assert.Equal(@"Fabricated App\Sprint 13", result.GetProperty("iterationPath").GetString());
    }

    [Fact]
    public async Task Create_ReturnsYourEarlierItemWithTheSameKeyInsteadOfASecondOne()
    {
        await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "Retry", "--body", "Text.", "--dry-run");
        string key = Result().GetProperty("key").GetString()!;
        Edits.Items[77] = FakeWorkItemEditClient.Item(77, ("System.Title", "Retry"), ("System.State", "Active"), ("System.Description", $"Text.\n\n<!-- ado-write:{key} -->"));
        Edits.Items[78] = FakeWorkItemEditClient.Item(78, ("System.Title", "Retry"), ("System.Description", "Someone else's text"));
        Edits.QueryIds.AddRange([78, 77]);
        Edits.Creates.Clear();
        Edits.Queries.Clear();
        _output.GetStringBuilder().Clear();

        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "Retry", "--body", "Text.", "--agent", "Another Agent");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Edits.Creates);
        JsonElement result = Result();
        Assert.Equal("existing", result.GetProperty("outcome").GetString());
        Assert.Equal(77, result.GetProperty("workItemId").GetInt32());
        Assert.Equal("Active", result.GetProperty("state").GetString());
        Assert.Contains("already exists", result.GetProperty("notice").GetString(), StringComparison.Ordinal);
        string query = Assert.Single(Edits.Queries);
        Assert.Contains("[System.WorkItemType] = 'Task' AND [System.Title] = 'Retry' AND [System.CreatedBy] = @Me", query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_QuotesATitleWithAnApostropheInTheLookup()
    {
        await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "Don't retry");

        Assert.Contains("[System.Title] = 'Don''t retry'", Edits.Queries.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_DryRunValidatesWithAzureDevOpsAndShowsTheBody()
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "Retry", "--body", "Text.", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.True(Edits.Creates.Single().ValidateOnly);
        JsonElement result = Result();
        Assert.Equal("preview", result.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("workItemId").ValueKind);
        Assert.StartsWith("Text.\n\n<!-- ado-write:", result.GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.False(result.TryGetProperty("markerKept", out _));
    }

    [Fact]
    public async Task Create_SetsOtherFieldsInTheirOwnTypes()
    {
        _session.FakePeople.Matches["reviewer@example.com"] = [Fabricated.Reviewer];

        int exitCode = await Run(
            "work-item", "create", "--project", Fabricated.Project, "--type", "Bug", "--title", "T",
            "--field", "microsoft.vsts.common.priority=2", "--field", "Custom.Notes=**bold**", "--field", "Custom.Reviewer=reviewer@example.com");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonPatchDocument patch = Edits.Creates.Single().Patch;
        Assert.Equal(2, Value(patch, "/fields/Microsoft.VSTS.Common.Priority"));
        Assert.Equal("**bold**", Value(patch, "/fields/Custom.Notes"));
        Assert.Equal("Markdown", Value(patch, "/multilineFieldsFormat/Custom.Notes"));
        Assert.Equal("reviewer@example.com", Value(patch, "/fields/Custom.Reviewer"));
        JsonElement fields = Result().GetProperty("fields");
        Assert.Equal("2", fields.GetProperty("Microsoft.VSTS.Common.Priority").GetString());
        Assert.Equal($"{Fabricated.Reviewer.DisplayName} (reviewer@example.com)", fields.GetProperty("Custom.Reviewer").GetString());
    }

    [Fact]
    public async Task Create_SetsDatesAsUtcAndBooleans()
    {
        int exitCode = await Run(
            "work-item", "create", "--project", Fabricated.Project, "--type", "Defect", "--title", "T",
            "--field", "Custom.Due=2026-12-31T17:00:00+01:00", "--field", "Custom.Blocking=TRUE");

        Assert.Equal(ExitCodes.Success, exitCode);
        JsonPatchDocument patch = Edits.Creates.Single().Patch;
        Assert.Equal("2026-12-31T16:00:00.0000000Z", Value(patch, "/fields/Custom.Due"));
        Assert.Equal(true, Value(patch, "/fields/Custom.Blocking"));
    }

    [Theory]
    [InlineData("Task", "System.Title=Other", "useDedicatedOption")]
    [InlineData("Task", "Microsoft.VSTS.TCM.ReproSteps=x", "useDedicatedOption")]
    [InlineData("Task", "Nope.Field=1", "fieldNotFound")]
    [InlineData("Task", "Custom.Unused=1", "fieldNotOnType")]
    [InlineData("Task", "System.CreatedDate=2026-01-01", "fieldReadOnly")]
    [InlineData("Task", "Microsoft.VSTS.Common.Priority=high", "invalidFieldValue")]
    [InlineData("Task", "Microsoft.VSTS.Scheduling.RemainingWork=1,5", "invalidFieldValue")]
    [InlineData("Task", "Microsoft.VSTS.Scheduling.RemainingWork=NaN", "invalidFieldValue")]
    [InlineData("Task", "Microsoft.VSTS.Scheduling.RemainingWork=Infinity", "invalidFieldValue")]
    [InlineData("Defect", "Custom.Blocking=yes", "invalidFieldValue")]
    [InlineData("Task", "=1", "invalidField")]
    [InlineData("Task", "NoValue", "invalidField")]
    public async Task Create_RefusesAFieldItCannotSetAndCreatesNothing(string type, string field, string code)
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", type, "--title", "T", "--field", field);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Fact]
    public async Task Create_RefusesTheSameFieldTwice()
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--field", "Custom.A=1", "--field", "custom.a=2");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("duplicateField", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(@"Fabricated App\Release 2\Sprint 12", @"Fabricated App\Release 2\Sprint 12")]
    [InlineData(@"Release 2\Sprint 12", @"Fabricated App\Release 2\Sprint 12")]
    [InlineData("sprint 13", @"Fabricated App\Sprint 13")]
    public async Task Create_FindsASprintByPathOrByItsOwnName(string sprint, string path)
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--sprint", sprint);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(path, Value(Edits.Creates.Single().Patch, "/fields/System.IterationPath"));
    }

    [Theory]
    [InlineData("Sprint 12", "sprintAmbiguous")]
    [InlineData("Sprint 99", "sprintNotFound")]
    public async Task Create_RefusesASprintThatIsNotExactlyOne(string sprint, string code)
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--sprint", sprint);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Fact]
    public async Task Create_ReportsATypeTheProjectDoesNotHave()
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Epic", "--title", "T");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("typeNotFound", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Create_ReportsAParentThatDoesNotExist()
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--parent", "404");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("parentNotFound", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Fact]
    public async Task Create_UsesTheConfiguredProjectWhenNoneIsGiven()
    {
        _configuration.DefaultProject = "Configured";

        int exitCode = await Run("work-item", "create", "--type", "Task", "--title", "T");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("Configured", Edits.Creates.Single().Project);
    }

    [Fact]
    public async Task Create_AsksForAProjectWhenNoneIsGivenOrConfigured()
    {
        int exitCode = await Run("work-item", "create", "--type", "Task", "--title", "T");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("projectRequired", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Fact]
    public async Task Create_SaysWhyAzureDevOpsRefusedTheWorkItem()
    {
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.BadRequest, "TF401320: Rule Error for field Severity. Error code: Required.", null);

        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Defect", "--title", "T", "--dry-run");

        Assert.Equal(ExitCodes.Error, exitCode);
        JsonElement error = Envelope().GetProperty("errors")[0];
        Assert.Equal("workItemRefused", error.GetProperty("code").GetString());
        Assert.Contains("Rule Error for field Severity", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_WaitsForACreateThatGotNoAnswerInsteadOfMakingASecondItem()
    {
        string[] create = ["work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", $"Unanswered {Guid.NewGuid():N}"];
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.ServiceUnavailable, "Down.", null);
        Assert.Equal(ExitCodes.Error, await Run(create));
        Edits.SaveFailure = null;
        Edits.Creates.Clear();

        _clock.Now += TimeSpan.FromMinutes(1);
        int exitCode = await RunAgain(create);

        Assert.Equal(ExitCodes.Error, exitCode);
        JsonElement error = Envelope().GetProperty("errors")[0];
        Assert.Equal("createUnanswered", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("transient").GetBoolean());
        Assert.Empty(Edits.Creates);

        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(ExitCodes.Success, await RunAgain(create));
        Assert.Equal("created", Result().GetProperty("outcome").GetString());
        Assert.Single(Edits.Creates);
    }

    [Fact]
    public async Task Create_DoesNotWaitForAnUnansweredCreateDatedInTheFuture()
    {
        string[] create = ["work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", $"Clock {Guid.NewGuid():N}"];
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.ServiceUnavailable, "Down.", null);
        Assert.Equal(ExitCodes.Error, await Run(create));
        Edits.SaveFailure = null;

        _clock.Now -= TimeSpan.FromHours(3);

        Assert.Equal(ExitCodes.Success, await RunAgain(create));
        Assert.Equal("created", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Create_WaitsOnlyForTheUnansweredItemNotForAnotherTitleWithTheSameKey()
    {
        string key = $"shared-{Guid.NewGuid():N}";
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.ServiceUnavailable, "Down.", null);
        Assert.Equal(ExitCodes.Error, await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "First", "--key", key));
        Edits.SaveFailure = null;

        int exitCode = await RunAgain("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "Second", "--key", key);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("created", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Create_CreatesRightAfterAzureDevOpsRefusedTheItem()
    {
        string[] create = ["work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", $"Refused {Guid.NewGuid():N}"];
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.BadRequest, "TF401320: Rule Error for field Severity.", null);
        Assert.Equal(ExitCodes.Error, await Run(create));
        Edits.SaveFailure = null;

        Assert.Equal(ExitCodes.Success, await RunAgain(create));
        Assert.Equal("created", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Create_RefusesABodyFileLongerThanItReads()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ado-write-body-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(path, new string('x', CommentOptions.MaxBodyFileLength + 1));
        try
        {
            int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--body-file", path);

            Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
            Assert.Equal("bodyFileTooLarge", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
            Assert.Null(_factory.Pat);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task BodyPipedIn_IsReadAsUtf8_WhateverTheConsoleCodePage()
    {
        using var piped = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("Zażółć gęślą jaźń ✓"));
        using TextReader reader = CommentOptions.PipedInput(piped);

        Assert.Equal("Zażółć gęślą jaźń ✓", await CommentOptions.ReadBoundedAsync(reader, CancellationToken.None));
    }

    [Fact]
    public async Task Create_SaysWhenAzureDevOpsDroppedTheMarker()
    {
        Edits.KeepsBody = false;

        await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T");

        Assert.False(Result().GetProperty("markerKept").GetBoolean());
    }

    [Fact]
    public async Task Create_AsksForAMailAddressWhenYourAccountNameIsUnknown()
    {
        _session.FakePeople.SignedIn = Fabricated.Author;

        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--assignee", "me");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("assigneeNotFound", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Theory]
    [InlineData("ghost@example.com", "assigneeNotFound")]
    [InlineData("00000000-0000-0000-0000-00000000b002", "invalidAssignee")]
    public async Task Create_RefusesAnAssigneeItCannotName(string assignee, string code)
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--assignee", assignee);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Theory]
    [InlineData("typeRequired", "--title", "T")]
    [InlineData("titleRequired", "--type", "Task")]
    [InlineData("titleTooLong", "--type", "Task", "--title", "x256")]
    [InlineData("invalidTag", "--type", "Task", "--title", "T", "--tag", "a;b")]
    [InlineData("invalidKey", "--type", "Task", "--title", "T", "--key", "no spaces")]
    [InlineData("invalidBody", "--type", "Task", "--title", "T", "--body", "<!-- ado-write:planted -->")]
    [InlineData("invalidWorkItemId", "--type", "Task", "--title", "T", "--parent", "x")]
    [InlineData("invalidPullRequestId", "--type", "Task", "--title", "T", "--pr", "0")]
    [InlineData("conflictingOptions", "--type", "Task", "--title", "T", "--body", "a", "--body-file", "b.md")]
    public async Task Create_RejectsIncompleteInputBeforeCallingAzureDevOps(string code, params string[] options)
    {
        string[] args = [.. options.Select(option => option == "x256" ? new string('x', 256) : option)];

        int exitCode = await Run(["work-item", "create", "--project", Fabricated.Project, .. args]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    [Theory]
    [InlineData("--parent", "https://dev.azure.com/second/Payments/_workitems/edit/55")]
    [InlineData("--pr", "https://dev.azure.com/second/Payments/_git/Api/pullrequest/42")]
    public async Task Create_RefusesAParentOrPullRequestFromAnotherOrganization(string option, string url)
    {
        Edits.Items[55] = FakeWorkItemEditClient.Item(55, ("System.Title", "Pay by card"));

        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", option, url);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("organizationMismatch", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Empty(Edits.Creates);
    }

    [Fact]
    public async Task Create_AcceptsAParentUrlFromTheConfiguredOrganization()
    {
        Edits.Items[55] = FakeWorkItemEditClient.Item(55, ("System.Title", "Pay by card"));

        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--parent", "https://dev.azure.com/fabricated/Fabricated%20App/_workitems/edit/55");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(55, Result().GetProperty("parentId").GetInt32());
    }

    [Theory]
    [InlineData("<!-- ado-write:planted -->")]
    [InlineData("Agent*with*stars and a very long name that goes past the sixty four character limit")]
    public async Task Create_RefusesAnAgentNameItCannotPutInTheFooter(string agent)
    {
        int exitCode = await Run("work-item", "create", "--project", Fabricated.Project, "--type", "Task", "--title", "T", "--agent", agent);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("invalidAgent", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    private static object? Value(JsonPatchDocument patch, string path) =>
        patch.FirstOrDefault(operation => operation.Path == path)?.Value;

    private Task<int> RunAgain(params string[] args)
    {
        _output.GetStringBuilder().Clear();
        return Run(args);
    }

    private Task<int> Run(params string[] args) =>
        new ToolComposition(
                _configuration,
                new JsonOutput(_output),
                _clock,
                credentialVault: _vault,
                toolKind: ToolKind.Write)
            .CreateUmbrella("ado-write", [PullRequestWriteModule.Create(_factory, WriteApproval.Granted), WorkItemWriteModule.Create(_factory, WriteApproval.Granted)])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);

    private JsonElement Envelope() => JsonDocument.Parse(_output.ToString()).RootElement;

    private JsonElement Result() => Envelope().GetProperty("results")[0];

    private sealed class SteppedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
