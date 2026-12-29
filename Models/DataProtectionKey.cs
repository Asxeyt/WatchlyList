namespace KategoriSecici.Models;

/// <summary>Oturum cerezlerini sifreleyen anahtarlar. Tablo: data_protection_keys</summary>
public class DataProtectionKey
{
    public int Id { get; set; }
    public string? FriendlyName { get; set; }
    public string Xml { get; set; } = string.Empty;
}
