namespace KategoriSecici.Models;

/// <summary>Arkadaslik istegi / arkadaslik. Status: 0 = bekliyor, 1 = kabul edildi.</summary>
public class Friendship
{
    public int Id { get; set; }

    /// <summary>Istegi gonderen kullanici</summary>
    public int RequesterId { get; set; }

    /// <summary>Istegi alan kullanici</summary>
    public int AddresseeId { get; set; }

    public int Status { get; set; } = FriendshipStatus.Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? RespondedAt { get; set; }
}

public static class FriendshipStatus
{
    public const int Pending = 0;
    public const int Accepted = 1;
}
