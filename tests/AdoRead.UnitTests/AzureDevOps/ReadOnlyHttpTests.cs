using System.Net;
using System.Text.RegularExpressions;
using AdoRead.AzureDevOps;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoRead.UnitTests.AzureDevOps;

/// <summary>
/// The read tools can't change Azure DevOps: every request leaves through <see cref="ReadOnlyHandler"/>,
/// which refuses anything but a read, and no code in them builds a connection any other way.
/// </summary>
public sealed partial class ReadOnlyHttpTests
{
    private static readonly Uri Organization = new("https://dev.azure.com/fabricated/");

    [Theory]
    [InlineData("GET", "https://dev.azure.com/fabricated/Proj/_apis/wit/workitems/1")]
    [InlineData("HEAD", "https://dev.azure.com/fabricated/_apis/connectionData")]
    [InlineData("OPTIONS", "https://dev.azure.com/fabricated/_apis/")]
    [InlineData("POST", "https://dev.azure.com/fabricated/Proj/_apis/wit/wiql")]
    [InlineData("POST", "https://dev.azure.com/fabricated/Proj/Team/_apis/wit/wiql/")]
    [InlineData("POST", "https://dev.azure.com/fabricated/Proj/_apis/wiki/wikis/Proj.wiki/pagesbatch")]
    [InlineData("POST", "https://almsearch.dev.azure.com/fabricated/Proj/_apis/search/wikisearchresults")]
    public async Task AReadIsSent(string method, string url)
    {
        var transport = new RecordingTransport();
        using HttpClient client = ReadOnlyHttp.Client(Organization, transport);

        using HttpResponseMessage response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(transport.Sent);
    }

    [Theory]
    [InlineData("PATCH", "https://dev.azure.com/fabricated/Proj/_apis/wit/workitems/1")]
    [InlineData("POST", "https://dev.azure.com/fabricated/Proj/_apis/wit/workitems/$Task")]
    [InlineData("POST", "https://dev.azure.com/fabricated/Proj/_apis/build/builds")]
    [InlineData("POST", "https://dev.azure.com/fabricated/Proj/_apis/wit/wiql/extra")]
    [InlineData("PUT", "https://dev.azure.com/fabricated/Proj/_apis/wiki/wikis/Proj.wiki/pages")]
    [InlineData("DELETE", "https://dev.azure.com/fabricated/Proj/_apis/git/repositories/r/pullrequests/1/threads/2")]
    public async Task AnythingElseIsRefusedBeforeItLeaves(string method, string url)
    {
        var transport = new RecordingTransport();
        using HttpClient client = ReadOnlyHttp.Client(Organization, transport);

        await Assert.ThrowsAsync<ReadOnlyViolationException>(() => client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url)));

        Assert.Empty(transport.Sent);
    }

    [Fact]
    public void EverySdkConnection_SendsThroughTheReadOnlyHandler()
    {
        using VssConnection connection = ReadOnlyHttp.Connect(Organization, "fabricated-token", new RecordingTransport());

        Assert.Contains(connection.DelegatingHandlers, handler => handler is ReadOnlyHandler);
    }

    /// <summary>No code in the read tools builds a connection or HTTP client except <see cref="ReadOnlyHttp"/>.</summary>
    [Fact]
    public void NoOtherCodeBuildsAConnection()
    {
        string source = Path.Combine(RepositoryRoot(), "src", "AdoRead.Core");
        string[] builders =
        [
            .. Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
                .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && Path.GetFileName(file) != "ReadOnlyHttp.cs")
                .SelectMany(file => File.ReadLines(file).Select((line, index) => (file, line, index)))
                .Where(entry => ConnectionBuilder().IsMatch(entry.line))
                .Select(entry => $"{Path.GetRelativePath(source, entry.file)}:{entry.index + 1}")
        ];

        Assert.Empty(builders);
    }

    /// <summary><c>new VssConnection(</c>, <c>new HttpClient(</c>, <c>new VssHttpMessageHandler(</c>, and their target-typed <c>X name = new(</c> forms.</summary>
    [GeneratedRegex(@"new\s+(VssConnection|HttpClient|VssHttpMessageHandler)\s*\(|\b(VssConnection|HttpClient|VssHttpMessageHandler)\s+\w+\s*=\s*new\s*\(")]
    private static partial Regex ConnectionBuilder();

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AdoRead.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }

    private sealed class RecordingTransport : HttpMessageHandler
    {
        public List<HttpRequestMessage> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
