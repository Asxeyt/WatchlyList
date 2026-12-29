namespace KategoriSecici.Models;

/// <summary>
/// Katalogdaki tek bir eser (film, dizi, anime, kitap...). Tablo: catalog_items
/// Bu tablo kullanicilardan bagimsizdir; ice aktarici (importer) ve canli aramalar doldurur.
/// </summary>
public class CatalogItem
{
    public long Id { get; set; }
    public MedyaKategori Kategori { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? OriginalTitle { get; set; }
    public string? TitleTr { get; set; }
    public short? Year { get; set; }
    public DateOnly? ReleaseDate { get; set; }
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public string? Genres { get; set; }
    public string? Overview { get; set; }
    public string? OverviewTr { get; set; }
    public float? Score { get; set; }
    public int? ScoreCount { get; set; }
    public float Popularity { get; set; }
    public float Trending { get; set; }
    public string? Price { get; set; }
    public string? Creators { get; set; }
    public string? CastText { get; set; }
    public string? TrailerUrl { get; set; }
    public bool IsAdult { get; set; }
    public string PrimarySource { get; set; } = string.Empty;
    public string PrimarySourceId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public string DisplayTitle(string lang) =>
        lang == "tr" && !string.IsNullOrWhiteSpace(TitleTr) ? TitleTr! : Title;

    public string DisplayOverview(string lang) =>
        lang == "tr" && !string.IsNullOrWhiteSpace(OverviewTr) ? OverviewTr! : (Overview ?? string.Empty);
}
