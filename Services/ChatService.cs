using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using KategoriSecici.Data;
using KategoriSecici.Models;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Services;

// ----------------------------------------------------------------------
// Sohbetin istemciye giden veri bicimleri (JSON)
// ----------------------------------------------------------------------

public record ChatUserDto(int Id, string UserName, string? AvatarUrl, bool Online);

public record ChatAttachmentDto(string Url, int W, int H);

public record ChatMessageDto(
    long Id,
    int C,
    int SenderId,
    string Body,
    int Kind,
    DateTime At,
    DateTime? EditedAt,
    bool Deleted,
    ChatAttachmentDto? Attachment);

public record ChatConversationDto(
    int Id,
    bool IsGroup,
    string? Name,
    List<ChatUserDto> Members,
    ChatMessageDto? Last,
    int Unread,
    DateTime LastMessageAt,
    Dictionary<int, long> Reads);

public record CallParticipantDto(int UserId, bool Muted, bool Deafened, bool Video, bool Screen);

/// <summary>Kim cevrimici (ayni kisi birden fazla sekmede acik olabilir).</summary>
public class PresenceTracker
{
    private readonly ConcurrentDictionary<int, int> _connections = new();

    /// <returns>true: kullanici bu baglantiyla cevrimici oldu (ilk sekme)</returns>
    public bool Connected(int userId) => _connections.AddOrUpdate(userId, 1, (_, n) => n + 1) == 1;

    /// <returns>true: kullanicinin son sekmesi de kapandi</returns>
    public bool Disconnected(int userId)
    {
        while (true)
        {
            if (!_connections.TryGetValue(userId, out var n))
            {
                return false;
            }

            if (n <= 1)
            {
                if (_connections.TryRemove(new KeyValuePair<int, int>(userId, n)))
                {
                    return true;
                }
            }
            else if (_connections.TryUpdate(userId, n - 1, n))
            {
                return false;
            }
        }
    }

    public bool IsOnline(int userId) => _connections.ContainsKey(userId);
}

/// <summary>
/// Sesli sohbet odalari (bellekte). Her sohbet odasinda en fazla bir arama olur;
/// bir kullanici ayni anda tek bir aramada bulunabilir.
/// Ses/goruntu sunucudan gecmez: tarayicilar birbirine dogrudan (WebRTC, uctan uca sifreli) baglanir,
/// sunucu sadece baglanti bilgilerini (teklif/cevap/ICE) iletir.
/// </summary>
public class CallManager
{
    public const int MaxParticipants = ChatService.MaxGroupMembers;

    public sealed class Participant
    {
        public required int UserId { get; init; }
        public required string ConnectionId { get; init; }
        public bool Muted { get; set; }
        public bool Deafened { get; set; }
        public bool Video { get; set; }
        public bool Screen { get; set; }
        public DateTime JoinedAt { get; } = DateTime.UtcNow;
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, Dictionary<int, Participant>> _rooms = new();
    private readonly Dictionary<int, int> _userRoom = new();

    public int? RoomOf(int userId)
    {
        lock (_lock)
        {
            return _userRoom.TryGetValue(userId, out var c) ? c : null;
        }
    }

    public Participant? Get(int conversationId, int userId)
    {
        lock (_lock)
        {
            return _rooms.TryGetValue(conversationId, out var room) && room.TryGetValue(userId, out var p) ? p : null;
        }
    }

    /// <returns>(katilabildi mi, oda daha once bos muydu, kullanicinin ayrildigi eski oda)</returns>
    public (bool Ok, bool WasEmpty, int? LeftRoom) Join(int conversationId, int userId, string connectionId)
    {
        lock (_lock)
        {
            int? left = null;
            if (_userRoom.TryGetValue(userId, out var old))
            {
                RemoveLocked(old, userId);
                if (old != conversationId)
                {
                    left = old;
                }
            }

            if (!_rooms.TryGetValue(conversationId, out var room))
            {
                room = new Dictionary<int, Participant>();
                _rooms[conversationId] = room;
            }

            if (room.Count >= MaxParticipants)
            {
                return (false, false, left);
            }

            var wasEmpty = room.Count == 0;
            room[userId] = new Participant { UserId = userId, ConnectionId = connectionId };
            _userRoom[userId] = conversationId;
            return (true, wasEmpty, left);
        }
    }

    /// <returns>kullanicinin ayrildigi oda (yoksa null)</returns>
    public int? Leave(int userId, string? onlyConnectionId = null)
    {
        lock (_lock)
        {
            if (!_userRoom.TryGetValue(userId, out var c))
            {
                return null;
            }

            if (onlyConnectionId is not null &&
                _rooms.TryGetValue(c, out var room) &&
                room.TryGetValue(userId, out var p) &&
                p.ConnectionId != onlyConnectionId)
            {
                return null;
            }

            RemoveLocked(c, userId);
            return c;
        }
    }

    private void RemoveLocked(int conversationId, int userId)
    {
        _userRoom.Remove(userId);
        if (_rooms.TryGetValue(conversationId, out var room))
        {
            room.Remove(userId);
            if (room.Count == 0)
            {
                _rooms.Remove(conversationId);
            }
        }
    }

    public List<CallParticipantDto> Participants(int conversationId)
    {
        lock (_lock)
        {
            return _rooms.TryGetValue(conversationId, out var room)
                ? room.Values.OrderBy(x => x.JoinedAt).Select(x => new CallParticipantDto(x.UserId, x.Muted, x.Deafened, x.Video, x.Screen)).ToList()
                : new List<CallParticipantDto>();
        }
    }

    public Dictionary<int, List<CallParticipantDto>> Snapshot(IEnumerable<int> conversationIds)
    {
        var result = new Dictionary<int, List<CallParticipantDto>>();
        foreach (var id in conversationIds)
        {
            var list = Participants(id);
            if (list.Count > 0)
            {
                result[id] = list;
            }
        }

        return result;
    }

    public bool InSameRoom(int a, int b)
    {
        lock (_lock)
        {
            return _userRoom.TryGetValue(a, out var ra) && _userRoom.TryGetValue(b, out var rb) && ra == rb;
        }
    }
}

/// <summary>
/// Kullanici basina kayan pencere ile basit hiz siniri (mesaj/sinyal seli engellemek icin).
/// </summary>
public class ChatRateLimiter
{
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _hits = new();

    public bool Allow(string key, int max, TimeSpan window)
    {
        var now = DateTime.UtcNow;
        var q = _hits.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() > window)
            {
                q.Dequeue();
            }

            if (q.Count >= max)
            {
                return false;
            }

            q.Enqueue(now);
        }

        if (_hits.Count > 50_000)
        {
            _hits.Clear();
        }

        return true;
    }
}

/// <summary>
/// TURN sunucusu (coturn) icin gecici kullanici adi/sifre uretir (TURN REST API yontemi).
/// Sifre 12 saat gecerlidir; ortak gizli anahtar sadece sunucuda durur.
/// </summary>
public class TurnCredentials
{
    private readonly string? _secret;
    private readonly string? _host;

    public TurnCredentials(IConfiguration configuration)
    {
        _secret = configuration["TURN_SECRET"];
        _host = configuration["TURN_HOST"];
    }

    public object[] IceServers(int userId)
    {
        var list = new List<object>
        {
            new { urls = new[] { "stun:stun.l.google.com:19302", "stun:stun.cloudflare.com:3478" } }
        };

        if (!string.IsNullOrWhiteSpace(_secret) && !string.IsNullOrWhiteSpace(_host))
        {
            var expires = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
            var username = $"{expires}:{userId}";
            using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(_secret));
            var credential = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(username)));
            list.Add(new
            {
                urls = new[] { $"stun:{_host}:3478", $"turn:{_host}:3478?transport=udp", $"turn:{_host}:3478?transport=tcp" },
                username,
                credential
            });
        }

        return list.ToArray();
    }
}

/// <summary>Sohbet veritabani islemleri (hub ve controller ortak kullanir).</summary>
public class ChatService
{
    public const int MaxMessageLength = 4000;
    public const int MaxGroupMembers = 10;

    private readonly AppDbContext _db;
    private readonly PresenceTracker _presence;

    public ChatService(AppDbContext db, PresenceTracker presence)
    {
        _db = db;
        _presence = presence;
    }

    public Task<bool> IsMemberAsync(int conversationId, int userId) =>
        _db.ChatMembers.AnyAsync(x => x.ConversationId == conversationId && x.UserId == userId);

    public Task<List<int>> MemberIdsAsync(int conversationId) =>
        _db.ChatMembers.AsNoTracking().Where(x => x.ConversationId == conversationId).Select(x => x.UserId).ToListAsync();

    public Task<bool> AreFriendsAsync(int a, int b) =>
        _db.Friendships.AnyAsync(x => x.Status == FriendshipStatus.Accepted &&
                                      ((x.RequesterId == a && x.AddresseeId == b) || (x.RequesterId == b && x.AddresseeId == a)));

    public Task<List<int>> FriendIdsAsync(int userId) =>
        _db.Friendships.AsNoTracking()
            .Where(x => x.Status == FriendshipStatus.Accepted && (x.RequesterId == userId || x.AddresseeId == userId))
            .Select(x => x.RequesterId == userId ? x.AddresseeId : x.RequesterId)
            .ToListAsync();

    public static string DmKey(int a, int b) => $"{Math.Min(a, b)}:{Math.Max(a, b)}";

    /// <summary>Iki kisi arasindaki ozel sohbeti getirir, yoksa olusturur.</summary>
    public async Task<ChatConversation> GetOrCreateDmAsync(int me, int other)
    {
        var key = DmKey(me, other);
        var existing = await _db.ChatConversations.FirstOrDefaultAsync(x => x.DmKey == key);
        if (existing is not null)
        {
            // Hesap silinip ayni kimlik yeniden kullanilmissa uyeler eksik olabilir
            foreach (var uid in new[] { me, other })
            {
                if (!await _db.ChatMembers.AnyAsync(x => x.ConversationId == existing.Id && x.UserId == uid))
                {
                    _db.ChatMembers.Add(new ChatMember { ConversationId = existing.Id, UserId = uid });
                }
            }

            await _db.SaveChangesAsync();
            return existing;
        }

        var conv = new ChatConversation { IsGroup = false, DmKey = key, CreatedById = me };
        _db.ChatConversations.Add(conv);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // ayni anda iki kisi birden olusturduysa
            _db.ChangeTracker.Clear();
            return await _db.ChatConversations.FirstAsync(x => x.DmKey == key);
        }

        _db.ChatMembers.Add(new ChatMember { ConversationId = conv.Id, UserId = me });
        _db.ChatMembers.Add(new ChatMember { ConversationId = conv.Id, UserId = other });
        await _db.SaveChangesAsync();
        return conv;
    }

    public async Task<ChatConversation> CreateGroupAsync(int creator, IEnumerable<int> memberIds, string? name)
    {
        var conv = new ChatConversation { IsGroup = true, Name = CleanName(name), CreatedById = creator };
        _db.ChatConversations.Add(conv);
        await _db.SaveChangesAsync();
        foreach (var uid in memberIds.Append(creator).Distinct())
        {
            _db.ChatMembers.Add(new ChatMember { ConversationId = conv.Id, UserId = uid });
        }

        await _db.SaveChangesAsync();
        return conv;
    }

    public static string? CleanName(string? name)
    {
        var n = (name ?? string.Empty).Trim();
        n = new string(n.Where(ch => !char.IsControl(ch)).ToArray());
        return n.Length == 0 ? null : n.Length > 60 ? n[..60] : n;
    }

    public static string CleanBody(string? body)
    {
        var b = (body ?? string.Empty).Replace("\r\n", "\n").Trim();
        // gorunmez kontrol karakterlerini at (satir sonu ve tab haric)
        b = new string(b.Where(ch => !char.IsControl(ch) || ch == '\n' || ch == '\t').ToArray());
        return b.Length > MaxMessageLength ? b[..MaxMessageLength] : b;
    }

    public async Task<ChatMessage> AddSystemMessageAsync(int conversationId, int actorId, string body)
    {
        var msg = new ChatMessage { ConversationId = conversationId, SenderId = actorId, Body = body, Kind = ChatMessageKind.System };
        _db.ChatMessages.Add(msg);
        var conv = await _db.ChatConversations.FirstAsync(x => x.Id == conversationId);
        conv.LastMessageAt = msg.CreatedAt;
        await _db.SaveChangesAsync();
        return msg;
    }

    public static ChatMessageDto ToDto(ChatMessage m, ChatAttachment? a = null) => new(
        m.Id,
        m.ConversationId,
        m.SenderId,
        m.DeletedAt is null ? m.Body : string.Empty,
        (int)m.Kind,
        DateTime.SpecifyKind(m.CreatedAt, DateTimeKind.Utc),
        m.EditedAt is null ? null : DateTime.SpecifyKind(m.EditedAt.Value, DateTimeKind.Utc),
        m.DeletedAt is not null,
        m.DeletedAt is null && m.AttachmentId is not null
            ? new ChatAttachmentDto($"/Sohbet/Dosya/{m.AttachmentId:N}", a?.Width ?? 0, a?.Height ?? 0)
            : null);

    public async Task<List<ChatMessageDto>> ToDtosAsync(List<ChatMessage> rows)
    {
        var attIds = rows.Where(x => x.AttachmentId is not null).Select(x => x.AttachmentId!.Value).ToList();
        var atts = attIds.Count == 0
            ? new Dictionary<Guid, ChatAttachment>()
            : await _db.ChatAttachments.AsNoTracking()
                .Where(x => attIds.Contains(x.Id))
                .Select(x => new ChatAttachment { Id = x.Id, Width = x.Width, Height = x.Height })
                .ToDictionaryAsync(x => x.Id);
        return rows.Select(m => ToDto(m, m.AttachmentId is not null && atts.TryGetValue(m.AttachmentId.Value, out var a) ? a : null)).ToList();
    }

    public async Task<Dictionary<int, ChatUserDto>> UsersAsync(IEnumerable<int> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0)
        {
            return new Dictionary<int, ChatUserDto>();
        }

        var users = await _db.AppUsers.AsNoTracking()
            .Where(x => list.Contains(x.Id))
            .Select(x => new { x.Id, x.UserName, x.AvatarImagePath })
            .ToListAsync();
        var mediaTimes = await _db.AppUserMedias.AsNoTracking()
            .Where(x => list.Contains(x.AppUserId) && x.AvatarBytes != null)
            .Select(x => new { x.AppUserId, x.UpdatedAt })
            .ToDictionaryAsync(x => x.AppUserId, x => x.UpdatedAt);

        return users.ToDictionary(u => u.Id, u => new ChatUserDto(
            u.Id,
            u.UserName,
            !string.IsNullOrWhiteSpace(u.AvatarImagePath) ? u.AvatarImagePath
                : mediaTimes.TryGetValue(u.Id, out var t) ? AvatarUrl(u.Id, t) : null,
            _presence.IsOnline(u.Id)));
    }

    public static string AvatarUrl(int userId, DateTime updatedAt) =>
        $"/Account/ProfileMedia?userId={userId}&type=avatar&v={new DateTimeOffset(DateTime.SpecifyKind(updatedAt, DateTimeKind.Utc)).ToUnixTimeSeconds()}";

    /// <summary>Kullanicinin butun sohbetleri (son mesaj, okunmamis sayisi, uyeler).</summary>
    public async Task<List<ChatConversationDto>> ConversationsAsync(int me, IEnumerable<int>? onlyIds = null)
    {
        var myMemberships = _db.ChatMembers.AsNoTracking().Where(x => x.UserId == me);
        if (onlyIds is not null)
        {
            var only = onlyIds.ToList();
            myMemberships = myMemberships.Where(x => only.Contains(x.ConversationId));
        }

        var mine = await myMemberships.Select(x => new { x.ConversationId, x.LastReadMessageId }).ToListAsync();
        if (mine.Count == 0)
        {
            return new List<ChatConversationDto>();
        }

        var ids = mine.Select(x => x.ConversationId).ToList();
        var convs = await _db.ChatConversations.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync();
        var members = await _db.ChatMembers.AsNoTracking()
            .Where(x => ids.Contains(x.ConversationId))
            .Select(x => new { x.ConversationId, x.UserId, x.LastReadMessageId })
            .ToListAsync();

        var lastIds = await _db.ChatMessages.AsNoTracking()
            .Where(x => ids.Contains(x.ConversationId))
            .GroupBy(x => x.ConversationId)
            .Select(g => g.Max(x => x.Id))
            .ToListAsync();
        var lastRows = await _db.ChatMessages.AsNoTracking().Where(x => lastIds.Contains(x.Id)).ToListAsync();
        var lastByConv = (await ToDtosAsync(lastRows)).ToDictionary(x => x.C);

        var readByConv = mine.ToDictionary(x => x.ConversationId, x => x.LastReadMessageId);
        var unread = await _db.ChatMessages.AsNoTracking()
            .Where(x => ids.Contains(x.ConversationId) && x.SenderId != me && x.DeletedAt == null && x.Kind == ChatMessageKind.Text)
            .Join(_db.ChatMembers.Where(m => m.UserId == me), x => x.ConversationId, m => m.ConversationId, (x, m) => new { x.ConversationId, x.Id, m.LastReadMessageId })
            .Where(x => x.Id > x.LastReadMessageId)
            .GroupBy(x => x.ConversationId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);

        var users = await UsersAsync(members.Select(x => x.UserId));

        return convs
            .Select(c => new ChatConversationDto(
                c.Id,
                c.IsGroup,
                c.Name,
                members.Where(m => m.ConversationId == c.Id && users.ContainsKey(m.UserId)).Select(m => users[m.UserId]).ToList(),
                lastByConv.TryGetValue(c.Id, out var last) ? last : null,
                unread.TryGetValue(c.Id, out var n) ? n : 0,
                DateTime.SpecifyKind(c.LastMessageAt, DateTimeKind.Utc),
                members.Where(m => m.ConversationId == c.Id).ToDictionary(m => m.UserId, m => m.LastReadMessageId)))
            .OrderByDescending(x => x.LastMessageAt)
            .ToList();
    }

    public async Task<int> TotalUnreadAsync(int me) =>
        await _db.ChatMessages.AsNoTracking()
            .Where(x => x.SenderId != me && x.DeletedAt == null && x.Kind == ChatMessageKind.Text)
            .Join(_db.ChatMembers.Where(m => m.UserId == me), x => x.ConversationId, m => m.ConversationId, (x, m) => new { x.Id, m.LastReadMessageId })
            .CountAsync(x => x.Id > x.LastReadMessageId);
}
