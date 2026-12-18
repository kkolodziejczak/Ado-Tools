using System.Net;
using System.Text.Json;
using AdoRead.Commands;
using AdoRead.Credentials;
using AdoRead.Output;
using AdoWrite.Commands;
using Microsoft.VisualStudio.Services.WebApi;
using Microsoft.VisualStudio.Services.WebApi.Patch;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;

namespace AdoWrite.UnitTests.Commands;

/// <summary><c>work-item update</c>, driven through the CLI as an agent calls it.</summary>
public sealed class WorkItemUpdateToolTests
{
    private readonly FakeWriteSession _session = new();
    private readonly MemoryCredentialVault _vault = new();
    private readonly StringWriter _output = new();
    private readonly FakeWriteSessionFactory _factory;

    public WorkItemUpdateToolTests()
    {
        _factory = new FakeWriteSessionFactory(_session);
        _vault.Write(CredentialAccount.For(Fabricated.Organization), "fabricated-token");
        Edits.Items[Fabricated.WorkItemId] = BugIn("New");
    }

    private FakeWorkItemEditClient Edits => _session.FakeWorkItemEdits;

    internal static Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models.WorkItem BugIn(string state) =>
        FakeWorkItemEditClient.Item(
            Fabricated.WorkItemId,
            ("System.TeamProject", Fabricated.Project),
            ("System.WorkItemType", "Bug"),
            ("System.Title", "Login fails"),
            ("System.State", state));

    [Fact]
    public async Task Update_MovesTheItemToTheTypesSpellingOfTheStateAtTheRevisionItRead()
    {
        int exitCode = await Run("work-item", "update", "7", "--state", "active");

        Assert.Equal(ExitCodes.Success, exitCode);
        (int id, JsonPatchDocument patch, bool validateOnly) = Assert.Single(Edits.Updates);
        Assert.Equal((Fabricated.WorkItemId, false), (id, validateOnly));
        Assert.Equal(
            [(Operation.Test, "/rev", (object)3), (Operation.Add, "/fields/System.State", "Active")],
            patch.Select(operation => (operation.Operation, operation.Path, operation.Value)));
        Assert.Equal("workItemUpdate", Envelope().GetProperty("kind").GetString());
        JsonElement result = Result();
        Assert.Equal("updated", result.GetProperty("outcome").GetString());
        Assert.Equal("New", result.GetProperty("previousState").GetString());
        Assert.Equal("Active", result.GetProperty("state").GetString());
        Assert.Equal(4, result.GetProperty("revision").GetInt32());
        Assert.Equal("https://dev.azure.com/fabricated/Fabricated%20App/_workitems/edit/7", result.GetProperty("url").GetString());
        Assert.Equal(Fabricated.Author.DisplayName, result.GetProperty("actingAs").GetString());
        Assert.False(result.TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task Update_SendsTheReasonWhenGiven()
    {
        await Run("work-item", "update", "7", "--state", "Closed", "--reason", "Duplicate");

        JsonPatchDocument patch = Edits.Updates.Single().Patch;
        Assert.Equal("Duplicate", patch.Single(operation => operation.Path == "/fields/System.Reason").Value);
        Assert.Equal("Duplicate", Result().GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Update_LeavesAnItemAlreadyInTheStateAlone()
    {
        int exitCode = await Run("work-item", "update", "7", "--state", "new");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Edits.Updates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Update_RefusesAStateTheTypeDoesNotHaveAndNamesItsStates()
    {
        int exitCode = await Run("work-item", "update", "7", "--state", "Done");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        JsonElement error = Envelope().GetProperty("errors")[0];
        Assert.Equal("stateNotFound", error.GetProperty("code").GetString());
        Assert.Contains("New, Active, Closed", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Empty(Edits.Updates);
    }

    [Fact]
    public async Task Update_DryRunLetsAzureDevOpsCheckTheMoveAndChangesNothing()
    {
        int exitCode = await Run("work-item", "update", "7", "--state", "Closed", "--dry-run");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.True(Edits.Updates.Single().ValidateOnly);
        Assert.Equal("preview", Result().GetProperty("outcome").GetString());
        Assert.Equal(3, Result().GetProperty("revision").GetInt32());
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    public async Task Update_SaysTheItemChangedWhenItsRevisionMovedOn(HttpStatusCode status)
    {
        Edits.SaveFailure = new VssServiceResponseException(status, "TF26071: This work item has been changed by someone else.", null);

        int exitCode = await Run("work-item", "update", "7", "--state", "Active");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("workItemChanged", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Update_SaysTheItemChangedWhenARefusalCameFromAnEditMeanwhile()
    {
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.BadRequest, "TF401289: The test operation failed.", null);
        Edits.BeforeSave = () => Edits.Items[Fabricated.WorkItemId].Rev = 4;

        int exitCode = await Run("work-item", "update", "7", "--state", "Active");

        Assert.Equal(ExitCodes.Error, exitCode);
        Assert.Equal("workItemChanged", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Update_SaysWhyTheProcessRefusedTheMove()
    {
        Edits.SaveFailure = new VssServiceResponseException(HttpStatusCode.BadRequest, "TF401320: Rule Error for field State.", null);

        int exitCode = await Run("work-item", "update", "7", "--state", "Closed", "--dry-run");

        Assert.Equal(ExitCodes.Error, exitCode);
        JsonElement error = Envelope().GetProperty("errors")[0];
        Assert.Equal("workItemRefused", error.GetProperty("code").GetString());
        Assert.Contains("Rule Error for field State", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_ReportsAWorkItemThatDoesNotExist()
    {
        int exitCode = await Run("work-item", "update", "404", "--state", "Active");

        Assert.Equal(ExitCodes.NotFound, exitCode);
        Assert.Equal("workItemNotFound", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Update_MovesAndUnassignsInOneRevision()
    {
        Edits.Items[Fabricated.WorkItemId].Fields["System.AssignedTo"] = new IdentityRef { DisplayName = Fabricated.Author.DisplayName, UniqueName = "author@example.com" };

        int exitCode = await Run("work-item", "update", "7", "--state", "Active", "--assignee", "none");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(
            [(Operation.Test, "/rev", (object)3), (Operation.Add, "/fields/System.State", "Active"), (Operation.Add, "/fields/System.AssignedTo", "")],
            Edits.Updates.Single().Patch.Select(operation => (operation.Operation, operation.Path, operation.Value)));
        Assert.Equal(
            [("State", "New", "Active"), ("Assigned to", Fabricated.Author.DisplayName, "(nobody)")],
            Result().GetProperty("changes").EnumerateArray().Select(change => (change.GetProperty("field").GetString(), change.GetProperty("before").GetString(), change.GetProperty("after").GetString())));
    }

    [Fact]
    public async Task Update_AddsAndRemovesTagsAndSetsTheTitle()
    {
        Edits.Items[Fabricated.WorkItemId].Fields["System.Tags"] = "payments; needs-refinement";

        await Run("work-item", "update", "7", "--tag", "ready", "--remove-tag", "Needs-Refinement", "--title", "Login fails on retry");

        JsonPatchDocument patch = Edits.Updates.Single().Patch;
        Assert.Equal("payments; ready", patch.Single(operation => operation.Path == "/fields/System.Tags").Value);
        Assert.Equal("Login fails on retry", patch.Single(operation => operation.Path == "/fields/System.Title").Value);
        Assert.DoesNotContain(patch, operation => operation.Path == "/fields/System.State");
    }

    [Fact]
    public async Task Update_ReplacesTheParentAndLinksAPullRequestOnce()
    {
        Edits.Items[12] = FakeWorkItemEditClient.Item(12, ("System.Title", "Story"));
        Edits.Items[Fabricated.WorkItemId].Relations =
        [
            new() { Rel = "System.LinkTypes.Hierarchy-Reverse", Url = "https://dev.azure.com/fabricated/_apis/wit/workItems/11" }
        ];

        await Run("work-item", "update", "7", "--parent", "12", "--pr", "42", "--pr", "42");

        Assert.Equal(
            [(Operation.Test, "/rev"), (Operation.Remove, "/relations/0"), (Operation.Add, "/relations/-"), (Operation.Add, "/relations/-")],
            Edits.Updates.Single().Patch.Select(operation => (operation.Operation, operation.Path)));
        Assert.Equal(
            ["Parent: work item 11 → work item 12", "Pull request:  → PR 42 linked"],
            Result().GetProperty("changes").EnumerateArray().Select(change => $"{change.GetProperty("field").GetString()}: {change.GetProperty("before").GetString()} → {change.GetProperty("after").GetString()}"));
    }

    [Fact]
    public async Task Update_LeavesFieldsAlone_ThatAlreadyHoldTheValueOrPerson()
    {
        Edits.Items[Fabricated.WorkItemId].Fields["Microsoft.VSTS.Common.Priority"] = 2;
        Edits.Items[Fabricated.WorkItemId].Fields["Custom.Reviewer"] = new IdentityRef { DisplayName = Fabricated.Reviewer.DisplayName, UniqueName = "reviewer@example.com" };

        int exitCode = await Run("work-item", "update", "7", "--field", "Microsoft.VSTS.Common.Priority=2", "--field", "Custom.Reviewer=reviewer@example.com");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Edits.Updates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Update_ReassignsBetweenTwoPeopleWithOneName()
    {
        Edits.Items[Fabricated.WorkItemId].Fields["System.AssignedTo"] = new IdentityRef { DisplayName = Fabricated.Reviewer.DisplayName, UniqueName = "old@example.com" };

        int exitCode = await Run("work-item", "update", "7", "--assignee", "reviewer@example.com");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("reviewer@example.com", Edits.Updates.Single().Patch.Single(operation => operation.Path == "/fields/System.AssignedTo").Value);
        Assert.Equal($"{Fabricated.Reviewer.DisplayName} (reviewer@example.com)", Result().GetProperty("changes")[0].GetProperty("after").GetString());
    }

    [Fact]
    public async Task Update_LeavesADateAloneThatIsTheSameInstant()
    {
        Edits.Items[Fabricated.WorkItemId] = FakeWorkItemEditClient.Item(
            Fabricated.WorkItemId,
            ("System.TeamProject", Fabricated.Project),
            ("System.WorkItemType", "Defect"),
            ("System.Title", "Card declined"),
            ("System.State", "New"),
            ("Custom.Due", new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc)));

        int exitCode = await Run("work-item", "update", "7", "--field", "Custom.Due=2026-12-31");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Edits.Updates);
    }

    [Fact]
    public async Task Update_SendsATextFieldThatDiffersOnlyInCase_AndLeavesASameBooleanAlone()
    {
        Edits.Items[Fabricated.WorkItemId] = FakeWorkItemEditClient.Item(
            Fabricated.WorkItemId,
            ("System.TeamProject", Fabricated.Project),
            ("System.WorkItemType", "Defect"),
            ("System.Title", "Card declined"),
            ("System.State", "New"),
            ("Custom.Severity", "high"),
            ("Custom.Blocking", "True"));

        int exitCode = await Run("work-item", "update", "7", "--field", "Custom.Severity=High", "--field", "Custom.Blocking=true");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal(["/fields/Custom.Severity"], Edits.Updates.Single().Patch.Where(operation => operation.Path.StartsWith("/fields/Custom.", StringComparison.Ordinal)).Select(operation => operation.Path));
    }

    [Fact]
    public async Task Update_LeavesAnAreaAloneThatIsGivenWithoutItsProject()
    {
        Edits.Items[Fabricated.WorkItemId].Fields["System.AreaPath"] = $"{Fabricated.Project}\\Checkout";

        int exitCode = await Run("work-item", "update", "7", "--area", "Checkout");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Edits.Updates);
    }

    [Fact]
    public async Task Update_RefusesTheReasonTwice()
    {
        int exitCode = await Run("work-item", "update", "7", "--state", "Closed", "--reason", "Fixed", "--field", "System.Reason=Duplicate");

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal("conflictingOptions", Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Update_SendsNothingWhenTheItemAlreadyLooksAsAsked()
    {
        Edits.Items[Fabricated.WorkItemId].Fields["System.Tags"] = "ready";

        int exitCode = await Run("work-item", "update", "7", "--state", "New", "--tag", "Ready", "--title", "Login fails", "--assignee", "none");

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Empty(Edits.Updates);
        Assert.Equal("unchanged", Result().GetProperty("outcome").GetString());
        Assert.Empty(Result().GetProperty("changes").EnumerateArray());
    }

    [Theory]
    [InlineData("changeRequired", "7")]
    [InlineData("stateRequired", "7", "--reason", "Duplicate")]
    [InlineData("invalidTag", "7", "--remove-tag", "a;b")]
    [InlineData("invalidWorkItemId", "x", "--state", "Active")]
    public async Task Update_RejectsIncompleteInputBeforeCallingAzureDevOps(string code, params string[] args)
    {
        int exitCode = await Run(["work-item", "update", .. args]);

        Assert.Equal(ExitCodes.InvalidInputOrConfiguration, exitCode);
        Assert.Equal(code, Envelope().GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Null(_factory.Pat);
    }

    private Task<int> Run(params string[] args) =>
        new ToolComposition(
                new FixedConfigurationStore(),
                new JsonOutput(_output),
                TimeProvider.System,
                credentialVault: _vault,
                toolKind: ToolKind.Write)
            .CreateUmbrella("ado-write", [WorkItemWriteModule.Create(_factory, WriteApproval.Granted)])
            .InvokeAsync([.. args, "--compact"], CancellationToken.None);

    private JsonElement Envelope() => JsonDocument.Parse(_output.ToString()).RootElement;

    private JsonElement Result() => Envelope().GetProperty("results")[0];
}
