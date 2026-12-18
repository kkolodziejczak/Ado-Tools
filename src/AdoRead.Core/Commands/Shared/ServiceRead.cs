using AdoRead.AzureDevOps;
using AdoRead.Output;
using AdoRead.Privacy;

namespace AdoRead.Commands.Shared;

/// <summary>
/// One read whose Azure DevOps failure becomes the envelope's error, with a stable code and the scopes the
/// command needs, instead of an unexpected error. <see cref="ReadCommandContext"/> handles only
/// configuration, privacy, credential and timeout failures.
/// </summary>
internal static class ServiceRead
{
    public static async Task<SearchEnvelope<T>> RunAsync<T>(
        string kind,
        object query,
        EffectivePrivacy privacy,
        string scopes,
        Func<Task<(IReadOnlyList<T> Results, string Status, IReadOnlyList<SearchError> Errors)>> read,
        CommandServices services)
    {
        IReadOnlyList<T> results;
        string status;
        IReadOnlyList<SearchError> errors;
        try
        {
            (results, status, errors) = await read();
        }
        catch (PullRequestSourceException exception)
        {
            (results, status, errors) = Failed<T>(exception.Code, exception.Message, exception.Transient);
        }
        catch (PipelineSourceException exception)
        {
            (results, status, errors) = Failed<T>(exception.Code, exception.Message, exception.Transient);
        }
        catch (Exception exception) when (AdoReadExceptionTranslator.IsServiceFailure(exception) && exception is not TaskCanceledException)
        {
            (string code, string message, bool transient) = AdoReadExceptionTranslator.Describe(exception, scopes);
            (results, status, errors) = Failed<T>(code, message, transient);
        }

        return PrivacyEnvelopes.Describe(
            new SearchEnvelope<T>("1.0", kind, status, query, services.TimeProvider.GetUtcNow(), results, errors),
            privacy,
            []);
    }

    private static (IReadOnlyList<T> Results, string Status, IReadOnlyList<SearchError> Errors) Failed<T>(string code, string message, bool transient) =>
        ([], code == "notFound" ? "notFound" : "error", [new SearchError("azureDevOps", null, code, message, transient)]);
}
