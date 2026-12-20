using System.Globalization;
using System.Text;

namespace FSTService.Sync.Offline.Format;

/// <summary>Unicode NFKD search folding shared with native clients.</summary>
public static class NameFold
{
    public static string Fold(string? value)
    {
        var folded = new StringBuilder();
        foreach (var rune in (value ?? "").Normalize(NormalizationForm.FormKD).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;
            if (rune.Value is 9 or 10 or 11 or 12 or 13 or 32)
            {
                if (folded.Length > 0 && folded[^1] != ' ')
                    folded.Append(' ');
                continue;
            }
            folded.Append(Rune.ToLowerInvariant(rune).ToString());
        }
        return folded.ToString().TrimEnd(' ');
    }
}
