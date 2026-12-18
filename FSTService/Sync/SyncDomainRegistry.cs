using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace FSTService.Sync;

/// <summary>Builds one domain-specific versioned sync payload.</summary>
public interface ISyncDomainHandler
{
    /// <summary>Builds the payload using the parsed client cursor.</summary>
    SyncDomainResponse CreateResponse(SyncCursor cursor);

    /// <summary>Builds a response sharing state with all domains in this request.</summary>
    SyncDomainResponse CreateResponse(SyncCursor cursor, SyncRequestState state) =>
        CreateResponse(cursor);
}

/// <summary>Describes one versioned sync domain implementation.</summary>
public sealed record SyncDomainRegistration(
    string DomainId,
    int SchemaVersion,
    AppVersion MinAppVersion,
    AppVersion? MaxAppVersion,
    Type HandlerType,
    bool DefaultIncluded = true);

/// <summary>A resolved sync domain for the current application version.</summary>
public sealed record ResolvedSyncDomain(
    SyncDomainRegistration Registration,
    ISyncDomainHandler Handler);

/// <summary>The versioned response fragment for one sync domain.</summary>
public sealed record SyncDomainResponse(
    string DomainId,
    int SchemaVersion,
    string Epoch,
    long Revision,
    object Payload,
    bool CursorAvailable = true);

/// <summary>
/// Validates sync registrations once and routes app versions to the highest
/// matching schema version per domain.
/// </summary>
public sealed class SyncDomainRegistry
{
    private static readonly Regex DomainPattern = new(
        "^[a-z][a-z0-9-]{0,31}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly IReadOnlyList<SyncDomainRegistration>
        _registrations;
    private readonly IServiceProvider _services;

    public SyncDomainRegistry(
        IEnumerable<SyncDomainRegistration> registrations,
        IServiceProvider services)
    {
        _registrations = registrations.ToArray();
        Validate(_registrations);
        _services = services;
        RegisteredDomainIds = Array.AsReadOnly(
            _registrations
                .Select(registration => registration.DomainId)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray());
    }

    /// <summary>All registered IDs independent of app-version eligibility.</summary>
    public IReadOnlyCollection<string> RegisteredDomainIds { get; }

    /// <summary>Returns all matching domains, highest schema first per domain.</summary>
    public IReadOnlyDictionary<string, ResolvedSyncDomain> Resolve(
        AppVersion appVersion)
    {
        var resolved =
            new SortedDictionary<string, ResolvedSyncDomain>(
                StringComparer.Ordinal);
        foreach (var group in _registrations
                     .GroupBy(registration => registration.DomainId,
                         StringComparer.Ordinal))
        {
            var registration = group
                .Where(candidate =>
                    candidate.MinAppVersion <= appVersion
                    && (!candidate.MaxAppVersion.HasValue
                        || candidate.MaxAppVersion.Value >= appVersion))
                .OrderByDescending(candidate => candidate.SchemaVersion)
                .FirstOrDefault();
            if (registration is null)
                continue;

            resolved[group.Key] = new ResolvedSyncDomain(
                registration,
                (ISyncDomainHandler)_services.GetRequiredService(
                    registration.HandlerType));
        }

        return resolved;
    }

    public string VersionRangeKey(
        IReadOnlyDictionary<string, ResolvedSyncDomain> resolved)
        => string.Join(
            ';',
            resolved
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair =>
                {
                    var registration = pair.Value.Registration;
                    return string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{pair.Key}:{registration.SchemaVersion}:{registration.MinAppVersion}:{registration.MaxAppVersion?.ToString() ?? "*"}");
                }));

    private static void Validate(
        IReadOnlyList<SyncDomainRegistration> registrations)
    {
        if (registrations.Count == 0)
            throw new InvalidOperationException(
                "At least one sync domain registration is required.");

        var keys = new HashSet<(string DomainId, int SchemaVersion)>();
        foreach (var registration in registrations)
        {
            if (!DomainPattern.IsMatch(registration.DomainId))
                throw new InvalidOperationException(
                    $"Invalid sync domain id '{registration.DomainId}'.");
            if (registration.SchemaVersion <= 0)
                throw new InvalidOperationException(
                    $"Sync domain '{registration.DomainId}' must use a positive schema version.");
            if (!keys.Add((
                    registration.DomainId,
                    registration.SchemaVersion)))
            {
                throw new InvalidOperationException(
                    $"Duplicate sync domain registration for '{registration.DomainId}' schema {registration.SchemaVersion}.");
            }

            if (registration.MaxAppVersion.HasValue
                && registration.MinAppVersion
                    > registration.MaxAppVersion.Value)
            {
                throw new InvalidOperationException(
                    $"Sync domain '{registration.DomainId}' schema {registration.SchemaVersion} has an invalid version range.");
            }

            if (!typeof(ISyncDomainHandler)
                    .IsAssignableFrom(registration.HandlerType))
            {
                throw new InvalidOperationException(
                    $"Sync handler type '{registration.HandlerType.FullName}' does not implement ISyncDomainHandler.");
            }
        }
    }
}
