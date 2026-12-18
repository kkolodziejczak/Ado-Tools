using Microsoft.TeamFoundation.Policy.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.Identity.Client;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoWrite.AzureDevOps;

/// <summary>One connection authenticated with the organization's token, and the clients the write commands use.</summary>
public interface IAdoWriteSession : IAsyncDisposable
{
    IPullRequestCommentClient PullRequests { get; }

    IWorkItemCommentClient WorkItems { get; }

    IPeopleDirectory People { get; }

    IPullRequestReviewClient Reviews { get; }

    IPullRequestCreateClient PullRequestCreation { get; }

    IWorkItemEditClient WorkItemEdits { get; }

    IPullRequestUpdateClient PullRequestUpdates { get; }

    IPipelineWriteClient Pipelines { get; }
}

public interface IAdoWriteSessionFactory
{
    IAdoWriteSession Create(Uri organizationUrl, string pat);
}

public sealed class AdoWriteSessionFactory : IAdoWriteSessionFactory
{
    public IAdoWriteSession Create(Uri organizationUrl, string pat)
    {
        ArgumentNullException.ThrowIfNull(organizationUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(pat);

        VssConnection connection = Connect(organizationUrl, new VssBasicCredential(string.Empty, pat));
        try
        {
            return new AdoWriteSession(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The SDK resends a request after a 502, 503 or 504 answer, a POST too, so a comment Azure DevOps
    /// saved before it answered could be posted again past the marker check. This connection sends each
    /// request once; a failed write tells the caller to run the command again, which the key makes safe.
    /// </summary>
    internal static VssConnection Connect(Uri organizationUrl, VssCredentials credentials)
    {
        VssClientHttpRequestSettings settings = VssClientHttpRequestSettings.Default.Clone();
        settings.MaxRetryRequest = 0;
        return new VssConnection(organizationUrl, credentials, settings);
    }
}

internal sealed class AdoWriteSession : IAdoWriteSession
{
    private readonly VssConnection _connection;
    private readonly GitHttpClient _gitClient;
    private readonly WorkItemTrackingHttpClient _workItemClient;
    private readonly IdentityHttpClient _identityClient;
    private readonly PolicyHttpClient _policyClient;

    public AdoWriteSession(VssConnection connection)
    {
        _connection = connection;
        _gitClient = connection.GetClient<GitHttpClient>();
        _workItemClient = connection.GetClient<WorkItemTrackingHttpClient>();
        _identityClient = connection.GetClient<IdentityHttpClient>();
        _policyClient = connection.GetClient<PolicyHttpClient>();
        PullRequests = new SdkPullRequestCommentClient(_gitClient);
        WorkItems = new SdkWorkItemCommentClient(_workItemClient);
        People = new SdkPeopleDirectory(connection, _identityClient);
        Reviews = new SdkPullRequestReviewClient(_policyClient, _gitClient);
        PullRequestCreation = new SdkPullRequestCreateClient(_gitClient);
        WorkItemEdits = new SdkWorkItemEditClient(_workItemClient);
        PullRequestUpdates = new SdkPullRequestUpdateClient(_gitClient);
        _pipelinesClient = connection.GetClient<Microsoft.Azure.Pipelines.WebApi.PipelinesHttpClient>();
        _buildClient = connection.GetClient<Microsoft.TeamFoundation.Build.WebApi.BuildHttpClient>();
        _approvalClient = connection.GetClient<PipelineApprovalHttpClient>();
        Pipelines = new SdkPipelineWriteClient(_pipelinesClient, _buildClient, _approvalClient);
    }

    private readonly Microsoft.Azure.Pipelines.WebApi.PipelinesHttpClient _pipelinesClient;
    private readonly Microsoft.TeamFoundation.Build.WebApi.BuildHttpClient _buildClient;
    private readonly PipelineApprovalHttpClient _approvalClient;

    public IPipelineWriteClient Pipelines { get; }

    public IPullRequestUpdateClient PullRequestUpdates { get; }

    public IPullRequestCreateClient PullRequestCreation { get; }

    public IWorkItemEditClient WorkItemEdits { get; }

    public IPullRequestCommentClient PullRequests { get; }

    public IWorkItemCommentClient WorkItems { get; }

    public IPeopleDirectory People { get; }

    public IPullRequestReviewClient Reviews { get; }

    public ValueTask DisposeAsync()
    {
        _gitClient.Dispose();
        _workItemClient.Dispose();
        _identityClient.Dispose();
        _policyClient.Dispose();
        _pipelinesClient.Dispose();
        _buildClient.Dispose();
        _approvalClient.Dispose();
        _connection.Dispose();
        return ValueTask.CompletedTask;
    }
}
