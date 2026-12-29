namespace KategoriSecici.Models;

/// <summary>Bir eserin aranabilir isimlerinden biri. Tablo: catalog_titles</summary>
public class CatalogTitle
{
    public long Id { get; set; }
    public long ItemId { get; set; }
    public MedyaKategori Kategori { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Lang { get; set; }
    public string Norm { get; set; } = string.Empty;
    public float Popularity { get; set; }
    public bool IsAdult { get; set; }
}
