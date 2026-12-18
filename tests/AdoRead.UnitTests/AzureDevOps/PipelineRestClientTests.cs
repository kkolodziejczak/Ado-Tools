using System.Net;
using System.Text;
using AdoRead.AzureDevOps;
using Microsoft.TeamFoundation.Build.WebApi;

namespace AdoRead.UnitTests.AzureDevOps;

/// <summary>The environments and approvals REST resources, read as Azure DevOps documents them.</summary>
public sealed class PipelineRestClientTests
{
    private static readonly Uri Organization = new("https://dev.azure.com/fabricated/");

    [Fact]
    public async Task Deployments_NameTheRunPipelineStageAndResult()
    {
        var transport = new JsonTransport("""
            {"count":1,"value":[{"id":77,"environmentId":4,"stageName":"Deploy_Test","jobName":"Deploy","result":"succeeded",
              "definition":{"id":31,"name":"Web"},"owner":{"id":9002,"name":"20261217.1"},
              "queueTime":"2026-12-17T08:00:00Z","finishTime":"2026-12-17T08:05:00Z"}]}
            """);
        using var client = new PipelineRestClient(Organization, transport, disposeHandler: true);

        DeploymentRecord deployment = Assert.Single(await client.GetDeploymentsAsync("Payments", 4, 5, CancellationToken.None));

        Assert.Equal(new DeploymentRecord(77, 9002, "20261217.1", 31, "Web", "Deploy_Test", "Deploy", "succeeded", new DateTimeOffset(2026, 12, 17, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 17, 8, 5, 0, TimeSpan.Zero)), deployment);
        Assert.Equal("https://dev.azure.com/fabricated/Payments/_apis/distributedtask/environments/4/environmentdeploymentrecords?top=5&api-version=7.1", transport.Sent.Single());
    }

    [Fact]
    public async Task PendingApprovals_AskForThePersonsAndNameTheirRun()
    {
        var transport = new JsonTransport("""
            {"count":1,"value":[{"id":"6f2c4b1e-0000-0000-0000-000000000001","status":"pending","createdOn":"2026-12-17T09:00:00Z",
              "pipeline":{"id":"31","name":"Web","owner":{"id":9002,"name":"20261217.1"}}}]}
            """);
        using var client = new PipelineRestClient(Organization, transport, disposeHandler: true);
        Guid me = Guid.Parse("11111111-1111-1111-1111-111111111111");

        ApprovalRecord approval = Assert.Single(await client.GetPendingApprovalsAsync("Payments", me, CancellationToken.None));

        Assert.Equal(new ApprovalRecord(Guid.Parse("6f2c4b1e-0000-0000-0000-000000000001"), 9002, "20261217.1", 31, "Web", new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero)), approval);
        Assert.Equal($"https://dev.azure.com/fabricated/Payments/_apis/pipelines/approvals?state=pending&userIds={me}&$top=1000&api-version=7.1", transport.Sent.Single());
    }

    [Fact]
    public async Task TeamPages_AreReadUntilAShortPage()
    {
        var skips = new List<int>();

        IReadOnlyList<int> all = await SdkTeamClient.AllPagesAsync(skip =>
        {
            skips.Add(skip);
            return Task.FromResult(Enumerable.Range(skip, skip < 200 ? 100 : 7).ToList());
        });

        Assert.Equal([0, 100, 200], skips);
        Assert.Equal(207, all.Count);
    }

    [Fact]
    public async Task Environments_HaveTheirIdAndName()
    {
        var transport = new JsonTransport("""{"count":2,"value":[{"id":3,"name":"dev"},{"id":4,"name":"test"}]}""");
        using var client = new PipelineRestClient(Organization, transport, disposeHandler: true);

        IReadOnlyList<EnvironmentRecord> environments = await client.GetEnvironmentsAsync("Payments", CancellationToken.None);

        Assert.Equal([new EnvironmentRecord(3, "dev"), new EnvironmentRecord(4, "test")], environments);
    }

    [Fact]
    public void AnApprovalsStage_IsTheStageAboveItInTheTimeline()
    {
        Guid stage = Guid.NewGuid(), checkpoint = Guid.NewGuid(), approval = Guid.NewGuid();
        var records = new Dictionary<Guid, TimelineRecord>
        {
            [stage] = new() { Id = stage, RecordType = "Stage", Name = "Deploy to test" },
            [checkpoint] = new() { Id = checkpoint, ParentId = stage, RecordType = "Checkpoint" },
            [approval] = new() { Id = approval, ParentId = checkpoint, RecordType = "Checkpoint.Approval" }
        };

        Assert.Equal("Deploy to test", SdkPipelineCatalog.StageAbove(approval, records));
        Assert.Null(SdkPipelineCatalog.StageAbove(Guid.NewGuid(), records));
    }

    private sealed class JsonTransport(string json) : HttpMessageHandler
    {
        public List<string> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Sent.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
