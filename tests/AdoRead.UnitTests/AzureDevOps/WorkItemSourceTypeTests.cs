using System.Net;
using AdoRead.AzureDevOps;
using AdoRead.WorkItems;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoRead.UnitTests.AzureDevOps;

public sealed class WorkItemSourceTypeTests
{
    [Fact]
    public async Task GetTypes_MapsStatesFieldsAndTransitions()
    {
        var client = new TypeClient
        {
            Types =
            [
                new WorkItemType
                {
                    Name = "Defect",
                    ReferenceName = "Custom.Defect",
                    Description = " ",
                    States = [new WorkItemStateColor { Name = "New", Category = "Proposed" }],
                    FieldInstances = [new WorkItemTypeFieldInstance { ReferenceName = "Custom.Severity", Name = "Severity", AlwaysRequired = true }],
                    Transitions = new Dictionary<string, WorkItemStateTransition[]>
                    {
                        [""] = [new WorkItemStateTransition { To = "New" }],
                        ["New"] = [new WorkItemStateTransition { To = "Active" }, new WorkItemStateTransition { To = "Closed" }]
                    }
                },
                new WorkItemType { Name = " " }
            ]
        };

        IReadOnlyList<WorkItemTypeDocument> types = await new WorkItemSource(client).GetTypesAsync("Payments", CancellationToken.None);

        WorkItemTypeDocument defect = Assert.Single(types);
        Assert.Equal("Payments", client.Project);
        Assert.Null(defect.Description);
        Assert.Equal(new WorkItemStateDocument("New", "Proposed"), Assert.Single(defect.States!));
        Assert.Equal(new WorkItemTypeFieldDocument("Custom.Severity", "Severity", true), Assert.Single(defect.Fields!));
        Assert.Equal(["New"], defect.Transitions![""]);
        Assert.Equal(["Active", "Closed"], defect.Transitions["New"]);
    }

    [Fact]
    public async Task GetTypes_TurnsAnUnknownProjectIntoNotFound()
    {
        var client = new TypeClient { Failure = new VssServiceResponseException(HttpStatusCode.NotFound, "TF200016: project Nope", null) };

        WorkItemSourceException failure = await Assert.ThrowsAsync<WorkItemSourceException>(
            () => new WorkItemSource(client).GetTypesAsync("Nope", CancellationToken.None));

        Assert.Equal("notFound", failure.Code);
        Assert.DoesNotContain("Nope", failure.Message, StringComparison.Ordinal);
    }

    private sealed class TypeClient : IWorkItemTrackingClient
    {
        public IReadOnlyList<WorkItemType> Types { get; init; } = [];

        public Exception? Failure { get; init; }

        public string? Project { get; private set; }

        public Task<IReadOnlyList<WorkItemType>> GetWorkItemTypesAsync(string project, CancellationToken cancellationToken)
        {
            Project = project;
            return Failure is null ? Task.FromResult(Types) : throw Failure;
        }

        public Task<WorkItem> GetWorkItemAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, IReadOnlyList<string> fields, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WorkItemField2>> GetFieldsAsync(string project, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommentList> GetCommentsAsync(string project, int workItemId, string? continuationToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Stream> GetAttachmentContentAsync(string project, Guid attachmentId, string fileName, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
