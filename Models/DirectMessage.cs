using System.ComponentModel.DataAnnotations;

namespace KategoriSecici.Models;

/// <summary>Iki kullanici arasindaki yazili mesaj.</summary>
public class DirectMessage
{
    public long Id { get; set; }

    public int SenderId { get; set; }

    public int ReceiverId { get; set; }

    [Required]
    [StringLength(2000)]
    public string Body { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ReadAt { get; set; }
}
