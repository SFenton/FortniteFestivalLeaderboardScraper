using FSTService.Persistence;

namespace FSTService.Api;

/// <summary>
/// Gate for immediate admin path regeneration. Immediate generation promotes
/// mutable live <c>songs</c> rows outside the publication pipeline, so it must
/// never race a publication-safe staged promotion that owns a live
/// compare-and-swap at publication commit.
/// </summary>
/// <remarks>
/// Publication snapshot reads and live <c>songs</c> compare-and-swap promotion
/// do not share mutable state. The gate only rejects worker-side scrape-pass
/// staging or a working publication that still has pending staged promotions.
/// </remarks>
public static class AdminPathRegenerationGate
{
    public const string PublicationBoundReason =
        "Immediate path regeneration is unavailable while publication-bound "
        + "path artifacts are the read source. Path state changes through "
        + "worker scrape-pass staging, guarded max-score maintenance, or "
        + "POST /api/admin/path-generation/rearm, never through immediate "
        + "live promotion.";

    public const string StagingEnabledReason =
        "Immediate path regeneration is unavailable while publication-safe "
        + "scrape-pass staging is enabled. Paths are staged into the working "
        + "publication and promoted at publication commit.";

    public const string WorkingPublicationReason =
        "Immediate path regeneration is unavailable while a working "
        + "publication is building. Retry after the publication commits or "
        + "fails.";

    /// <summary>
    /// Returns the conflict reason, or null when immediate regeneration is
    /// safe.
    /// </summary>
    public static string? GetConflictReason(
        ScraperOptions options,
        Func<PublicationPointerState> pointerStateProvider)
        => GetConflictReason(
            options,
            pointerStateProvider,
            static _ => true);

    public static string? GetConflictReason(
        ScraperOptions options,
        Func<PublicationPointerState> pointerStateProvider,
        Func<long, bool>? hasPendingStagedPromotions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pointerStateProvider);
        if (options.EnableScrapePassPathGeneration)
            return StagingEnabledReason;

        var workingPublicationId =
            pointerStateProvider().WorkingPublicationId;
        if (workingPublicationId is not long publicationId)
            return null;

        return hasPendingStagedPromotions?.Invoke(publicationId) != false
            ? WorkingPublicationReason
            : null;
    }
}
