using Microsoft.VisualStudio.Services.Identity;
using Microsoft.VisualStudio.Services.Identity.Client;
using Microsoft.VisualStudio.Services.WebApi;

namespace AdoWrite.AzureDevOps;

/// <summary>Who the token belongs to, and who a mention names.</summary>
public interface IPeopleDirectory
{
    Task<Person> GetSignedInUserAsync(CancellationToken cancellationToken);

    /// <summary>Active people whose mail address or account name matches <paramref name="value"/>.</summary>
    Task<IReadOnlyList<Person>> FindAsync(string value, CancellationToken cancellationToken);

    /// <summary>The person with this identity ID, or null when Azure DevOps knows none.</summary>
    Task<Person?> GetAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>A person. <see cref="Account"/> is the sign-in name, usually the mail address, that a work item's identity fields take; null when Azure DevOps doesn't say.</summary>
public sealed record Person(Guid Id, string DisplayName, string? Account = null);

public sealed class SdkPeopleDirectory(VssConnection connection, IdentityHttpClient identities) : IPeopleDirectory
{
    public async Task<Person> GetSignedInUserAsync(CancellationToken cancellationToken)
    {
        await connection.ConnectAsync(cancellationToken);
        Identity identity = connection.AuthorizedIdentity;
        string? account = identity.Properties.TryGetValue("Account", out object? value) ? value as string : null;
        return new Person(identity.Id, identity.DisplayName, string.IsNullOrWhiteSpace(account) ? null : account);
    }

    public async Task<IReadOnlyList<Person>> FindAsync(string value, CancellationToken cancellationToken)
    {
        IdentitiesCollection matches = await identities.ReadIdentitiesAsync(
            IdentitySearchFilter.General,
            value,
            QueryMembership.None,
            propertyNameFilters: null,
            userState: null,
            cancellationToken);
        return matches
            .Where(identity => identity is { IsActive: true })
            .Select(identity => new Person(identity.Id, identity.DisplayName))
            .ToArray();
    }

    public async Task<Person?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        IdentitiesCollection matches = await identities.ReadIdentitiesAsync(
            [id],
            QueryMembership.None,
            propertyNameFilters: null,
            includeRestrictedVisibility: false,
            userState: null,
            cancellationToken);
        return matches.FirstOrDefault(identity => identity is not null) is { } identity ? new Person(identity.Id, identity.DisplayName) : null;
    }
}
