using System.Globalization;
using System.Text;

namespace Adjutant.Core.Services;

internal static class ContactText
{
    internal static string Fold(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var text = input.Replace("ß", "ss").Replace("ẞ", "SS").ToUpperInvariant();
        if (text.AsSpan().IndexOfAnyInRange((char)128, char.MaxValue) < 0) return text;
        return new string(text.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }
}
