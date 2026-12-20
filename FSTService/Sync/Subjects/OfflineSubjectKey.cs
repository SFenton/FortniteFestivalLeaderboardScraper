using System.Text.RegularExpressions;

namespace FSTService.Sync.Subjects;

/// <summary>Canonical public subject identifiers and their database kinds.</summary>
public sealed record OfflineSubjectKey(short Kind, string Id)
{
    private static readonly Regex HexAccountId = new(@"\A[0-9a-fA-F]{32}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Player = new(@"\Ap:[0-9a-f]{32}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Band = new(@"\Ab:[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public string WireKey => $"{(Kind == 0 ? "p" : "b")}:{Id}";
    public static bool TryParse(string value, out OfflineSubjectKey key)
    {
        key = null!;
        if (Player.IsMatch(value)) key = new(0, value[2..]);
        else if (Band.IsMatch(value)) key = new(1, value[2..]);
        return key is not null;
    }
    public static bool IsHexAccountId(string value) => HexAccountId.IsMatch(value);
    public static string Normalize(string value) => value.ToLowerInvariant();
    public static string NormalizeAccountId(string value) => HexAccountId.IsMatch(value) ? value.ToLowerInvariant() : value;
}
