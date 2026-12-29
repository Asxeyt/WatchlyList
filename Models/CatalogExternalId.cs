namespace KategoriSecici.Models;

/// <summary>Eserin dis kaynaklardaki kimligi (tmdb, imdb, mal, anilist, igdb, steam...). Tablo: catalog_external_ids</summary>
public class CatalogExternalId
{
    public string Source { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public long ItemId { get; set; }
}
