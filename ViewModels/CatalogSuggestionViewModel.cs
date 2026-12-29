using System.Text.Json.Serialization;

namespace KategoriSecici.ViewModels;

public class CatalogSuggestionViewModel
{
    /// <summary>Katalogdaki kaydin numarasi (catalog_items.id). Canli sonuclarda bos olabilir.</summary>
    public long? CatalogId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string AltName { get; set; } = string.Empty;

    public string Genre { get; set; } = string.Empty;

    public string PosterUrl { get; set; } = string.Empty;

    public string Summary { get; set; } = string.Empty;

    public string Score { get; set; } = string.Empty;

    public string Price { get; set; } = string.Empty;

    public string ReleaseDate { get; set; } = string.Empty;

    public string Year { get; set; } = string.Empty;

    public string Cast { get; set; } = string.Empty;

    public string Creator { get; set; } = string.Empty;

    public string TrailerUrl { get; set; } = string.Empty;

    public string DetailUrl { get; set; } = string.Empty;

    // --- Asagidakiler sadece sunucu icinde kullanilir (JSON'a yazilmaz) ---

    /// <summary>Canli sonucun geldigi kaynak: mal, steam, tvmaze, openlibrary, anilist, imdb...</summary>
    [JsonIgnore]
    public string Source { get; set; } = string.Empty;

    /// <summary>Kaynaktaki kimlik (ornek: MAL id 16498)</summary>
    [JsonIgnore]
    public string SourceId { get; set; } = string.Empty;

    /// <summary>Ayni eseri baska kaynaklarla eslestirmek icin ek kimlikler (ornek: imdb)</summary>
    [JsonIgnore]
    public Dictionary<string, string> ExternalIds { get; set; } = new();

    /// <summary>Arama motorunun eslesme seviyesi (5 tam, 3 on-ek, 0 benzer)</summary>
    [JsonIgnore]
    public int MatchLevel { get; set; }
}
