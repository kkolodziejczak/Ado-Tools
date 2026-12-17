using System.Net;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoRead.AzureDevOps;

/// <summary>
/// Turns Azure DevOps SDK failures into stable codes without leaking service messages.
/// </summary>
internal static class AdoReadExceptionTranslator
{
    /// <summary>A refused token arrives as <see cref="VssUnauthorizedException"/>, which is no <see cref="VssServiceException"/>.</summary>
    public static bool IsServiceFailure(Exception exception) =>
        exception is VssServiceException or VssUnauthorizedException or HttpRequestException or TaskCanceledException;

    public static ProjectCatalogException ProjectFailure(Exception exception)
    {
        (string code, string message, bool transient) = Describe(exception, "Project and Team (Read)");
        return new ProjectCatalogException(code, message, transient, exception);
    }

    public static PullRequestSourceException PullRequestFailure(Exception exception)
    {
        (string code, string message, bool transient) = Describe(exception, "Code (Read)");
        return new PullRequestSourceException(code, message, transient, exception);
    }

    public static WorkItemSourceException WorkItemFailure(Exception exception)
    {
        (string code, string message, bool transient) = Describe(exception, "Work Items (Read)");
        return new WorkItemSourceException(code, message, transient, exception);
    }

    public static WikiSourceException WikiFailure(Exception exception)
    {
        (string code, string message, bool transient) = Describe(exception, "Wiki (Read), and Code (Read) for a page read through its Git path");
        return new WikiSourceException(code, message, transient, exception);
    }

    public static PipelineSourceException PipelineFailure(Exception exception)
    {
        (string code, string message, bool transient) = Describe(exception, "Build (Read), Test Management (Read) and Code (Read)");
        return new PipelineSourceException(code, message, transient, exception);
    }

    /// <summary>Like <see cref="Describe(Exception)"/>, and a refused token also names the <paramref name="scopes"/> the command needs.</summary>
    internal static (string Code, string Message, bool Transient) Describe(Exception exception, string scopes)
    {
        (string code, string message, bool transient) = Describe(exception);
        return (code, TokenScopeHint.AppendTo(code, message, scopes), transient);
    }

    /// <summary>The stable code, safe message and transient flag of an SDK failure.</summary>
    internal static (string Code, string Message, bool Transient) Describe(Exception exception)
    {
        if (exception is VssServiceResponseException response)
        {
            return response.HttpStatusCode switch
            {
                HttpStatusCode.Unauthorized => ("unauthorized", "The PAT was rejected by Azure DevOps.", false),
                HttpStatusCode.Forbidden => ("forbidden", "The PAT cannot read this Azure DevOps resource.", false),
                HttpStatusCode.NotFound => ("notFound", "The Azure DevOps resource was not found.", false),
                HttpStatusCode.TooManyRequests => ("throttled", "Azure DevOps throttled the request.", true),
                >= HttpStatusCode.InternalServerError =>
                    ("serviceUnavailable", "Azure DevOps could not complete the request.", true),
                _ => ("azureDevOpsError", "Azure DevOps rejected the request.", false)
            };
        }

        return exception switch
        {
            VssUnauthorizedException => ("unauthorized", "The PAT was rejected by Azure DevOps.", false),
            TaskCanceledException => ("timeout", "The Azure DevOps request timed out.", true),
            HttpRequestException => ("networkError", "Azure DevOps could not be reached.", true),
            _ => ("azureDevOpsError", "Azure DevOps could not complete the request.", false)
        };
    }
}
