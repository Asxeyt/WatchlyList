using System.Globalization;
using System.Text;

namespace KategoriSecici.Services;

/// <summary>
/// SQL tarafindaki watchly_fold() fonksiyonunun C# karsiligi.
/// "Şeker Portakalı" -> "seker portakali", "Pokémon: The Movie" -> "pokemon the movie"
/// </summary>
public static class TextNormalizer
{
    public static string Fold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case 'İ' or 'I' or 'ı': sb.Append('i'); break;
                case 'Ş' or 'ş': sb.Append('s'); break;
                case 'Ğ' or 'ğ': sb.Append('g'); break;
                case 'Ü' or 'ü': sb.Append('u'); break;
                case 'Ö' or 'ö': sb.Append('o'); break;
                case 'Ç' or 'ç': sb.Append('c'); break;
                case 'Æ' or 'æ': sb.Append("ae"); break;
                case 'Œ' or 'œ': sb.Append("oe"); break;
                case 'ß': sb.Append("ss"); break;
                case 'Ø' or 'ø': sb.Append('o'); break;
                case 'Đ' or 'đ': sb.Append('d'); break;
                case 'Ł' or 'ł': sb.Append('l'); break;
                default: sb.Append(ch); break;
            }
        }

        var decomposed = sb.ToString().Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch))
            {
                if (!lastWasSpace)
                {
                    result.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            result.Append(char.ToLowerInvariant(ch));
            lastWasSpace = false;
        }

        return result.ToString().Trim().Normalize(NormalizationForm.FormC);
    }
}
