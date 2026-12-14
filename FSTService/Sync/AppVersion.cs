using System.Globalization;
using System.Text.RegularExpressions;

namespace FSTService.Sync;

/// <summary>A normalized, one-to-four-component application version.</summary>
public readonly record struct AppVersion : IComparable<AppVersion>
{
    private static readonly Regex VersionPattern = new(
        @"^\d{1,9}(\.\d{1,9}){0,3}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private AppVersion(
        int major,
        int minor,
        int patch,
        int build)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Build = build;
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Build { get; }

    /// <summary>Attempts to parse a bounded dotted numeric version.</summary>
    /// <param name="text">The version text.</param>
    /// <param name="version">The parsed version when successful.</param>
    /// <returns><see langword="true"/> when the version is valid.</returns>
    public static bool TryParse(
        string? text,
        out AppVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(text)
            || text.Length > 32
            || !VersionPattern.IsMatch(text))
        {
            return false;
        }

        var parts = text.Split('.');
        var values = new int[4];
        for (var index = 0; index < parts.Length; index++)
        {
            if (!int.TryParse(
                    parts[index],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out values[index]))
            {
                return false;
            }
        }

        version = new AppVersion(
            values[0],
            values[1],
            values[2],
            values[3]);
        return true;
    }

    public int CompareTo(AppVersion other)
    {
        var comparison = Major.CompareTo(other.Major);
        if (comparison != 0)
            return comparison;
        comparison = Minor.CompareTo(other.Minor);
        if (comparison != 0)
            return comparison;
        comparison = Patch.CompareTo(other.Patch);
        return comparison != 0
            ? comparison
            : Build.CompareTo(other.Build);
    }

    public static bool operator <(AppVersion left, AppVersion right) =>
        left.CompareTo(right) < 0;

    public static bool operator <=(AppVersion left, AppVersion right) =>
        left.CompareTo(right) <= 0;

    public static bool operator >(AppVersion left, AppVersion right) =>
        left.CompareTo(right) > 0;

    public static bool operator >=(AppVersion left, AppVersion right) =>
        left.CompareTo(right) >= 0;

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Major}.{Minor}.{Patch}.{Build}");
}
