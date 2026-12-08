using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoRead.AzureDevOps;

/// <summary>
/// The only way the read tools reach Azure DevOps. Every connection and HTTP client they build sends
/// through <see cref="ReadOnlyHandler"/>, so no code path in them can change anything, whatever the SDK
/// method it calls is named.
/// </summary>
internal static class ReadOnlyHttp
{
    /// <param name="transport">What sends the requests; null for the network. Tests pass a recorder.</param>
    public static VssConnection Connect(Uri organizationUrl, string pat, HttpMessageHandler? transport = null)
    {
        VssCredentials credentials = new VssBasicCredential(string.Empty, pat);
        VssHttpRequestSettings settings = VssClientHttpRequestSettings.Default.Clone();
        VssHttpMessageHandler inner = transport is null
            ? new VssHttpMessageHandler(credentials, settings)
            : new VssHttpMessageHandler(credentials, settings, transport);
        return new VssConnection(organizationUrl, inner, [new ReadOnlyHandler()]);
    }

    public static HttpClient Client(Uri organizationUrl, HttpMessageHandler transport) =>
        new(new ReadOnlyHandler { InnerHandler = transport }, disposeHandler: true) { BaseAddress = organizationUrl };
}

/// <summary>
/// Refuses every request that could change something. It lets through the methods HTTP defines as safe
/// (GET, HEAD, OPTIONS, the last of which the SDK uses to find its routes) and POST only to the read
/// queries Azure DevOps offers solely as POST: WIQL queries, the wiki page list and wiki search. A refused
/// request never leaves the process.
/// </summary>
internal sealed class ReadOnlyHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        IsRead(request)
            ? base.SendAsync(request, cancellationToken)
            : throw new ReadOnlyViolationException(request.Method, request.RequestUri);

    internal static bool IsRead(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get
        || request.Method == HttpMethod.Head
        || request.Method == HttpMethod.Options
        || (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath is { } path && IsPostRead(path.TrimEnd('/')));

    private static bool IsPostRead(string path) =>
        path.EndsWith("/_apis/wit/wiql", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("/_apis/search/wikisearchresults", StringComparison.OrdinalIgnoreCase)
        || (path.Contains("/_apis/wiki/wikis/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/pagesbatch", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A read tool tried to send a request that could change Azure DevOps. It is a defect in the tool, never sent.</summary>
public sealed class ReadOnlyViolationException(HttpMethod method, Uri? uri)
    : InvalidOperationException($"The read tools never change Azure DevOps, so this request was not sent: {method} {uri?.AbsolutePath}.");
