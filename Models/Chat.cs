using System.ComponentModel.DataAnnotations;

namespace KategoriSecici.Models;

/// <summary>
/// Sohbet odasi. Iki kisilik ozel sohbet (DM) ya da grup.
/// DM'lerde DmKey = "kucukId:buyukId" (ayni iki kisi icin tek oda olsun diye, benzersiz).
/// </summary>
public class ChatConversation
{
    public int Id { get; set; }

    public bool IsGroup { get; set; }

    [StringLength(60)]
    public string? Name { get; set; }

    [StringLength(32)]
    public string? DmKey { get; set; }

    public int CreatedById { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime LastMessageAt { get; set; } = DateTime.UtcNow;
}

public class ChatMember
{
    public int Id { get; set; }

    public int ConversationId { get; set; }

    public int UserId { get; set; }

    public DateTime JoinedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Bu kisinin okudugu son mesaj (okunmamis sayisi ve "goruldu" icin)</summary>
    public long LastReadMessageId { get; set; }
}

public enum ChatMessageKind
{
    Text = 0,
    System = 1
}

public class ChatMessage
{
    public long Id { get; set; }

    public int ConversationId { get; set; }

    public int SenderId { get; set; }

    [StringLength(4000)]
    public string Body { get; set; } = string.Empty;

    public ChatMessageKind Kind { get; set; } = ChatMessageKind.Text;

    public Guid? AttachmentId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? EditedAt { get; set; }

    public DateTime? DeletedAt { get; set; }
}

/// <summary>Sohbette paylasilan fotograf. Yeniden kodlanmis (meta veriler/konum bilgisi silinmis) hali saklanir.</summary>
public class ChatAttachment
{
    public Guid Id { get; set; }

    public int ConversationId { get; set; }

    public int UploaderId { get; set; }

    [StringLength(40)]
    public string ContentType { get; set; } = "image/webp";

    public int Width { get; set; }

    public int Height { get; set; }

    public int Size { get; set; }

    public byte[] Bytes { get; set; } = Array.Empty<byte>();

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
