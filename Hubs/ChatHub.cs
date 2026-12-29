using System.Security.Claims;
using KategoriSecici.Data;
using KategoriSecici.Models;
using KategoriSecici.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Hubs;

/// <summary>
/// Gercek zamanli sohbet: mesajlar, "yaziyor...", okundu bilgisi, cevrimici durumu ve sesli/goruntulu arama sinyalleri.
///
/// Guvenlik:
///  - Sadece giris yapmis kullanicilar baglanabilir ([Authorize], oturum cerezi).
///  - Baska siteden baglanma (Origin kontrolu) Program.cs'de engellenir.
///  - Her islemde oda uyeligi veritabanindan kontrol edilir.
///  - Mesaj ve sinyaller icin kullanici basina hiz siniri vardir.
///  - WebRTC sinyali sadece ayni aramadaki iki kisi arasinda iletilir.
/// </summary>
[Authorize]
public class ChatHub : Hub
{
    private const int MaxSignalLength = 64 * 1024;

    private readonly AppDbContext _db;
    private readonly ChatService _chat;
    private readonly PresenceTracker _presence;
    private readonly CallManager _calls;
    private readonly ChatRateLimiter _limiter;
    private readonly TurnCredentials _turn;
    private readonly LiveKitService _livekit;

    public ChatHub(AppDbContext db, ChatService chat, PresenceTracker presence, CallManager calls, ChatRateLimiter limiter, TurnCredentials turn, LiveKitService livekit)
    {
        _livekit = livekit;
        _db = db;
        _chat = chat;
        _presence = presence;
        _calls = calls;
        _limiter = limiter;
        _turn = turn;
    }

    private int Me => int.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static IReadOnlyList<string> Ids(IEnumerable<int> ids) => ids.Select(x => x.ToString()).ToList();

    public override async Task OnConnectedAsync()
    {
        var me = Me;
        if (me == 0)
        {
            Context.Abort();
            return;
        }

        if (_presence.Connected(me))
        {
            var friends = await _chat.FriendIdsAsync(me);
            await Clients.Users(Ids(friends)).SendAsync("presence", me, true);
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var me = Me;
        if (me != 0)
        {
            var left = _calls.Leave(me, Context.ConnectionId);
            if (left is not null)
            {
                await _livekit.RemoveAsync(left.Value, me);
                await BroadcastCallAsync(left.Value);
            }

            if (_presence.Disconnected(me))
            {
                var friends = await _chat.FriendIdsAsync(me);
                await Clients.Users(Ids(friends)).SendAsync("presence", me, false);
            }
        }

        await base.OnDisconnectedAsync(exception);
    }

    // ------------------------------------------------------------------
    // Mesajlar
    // ------------------------------------------------------------------

    public async Task<ChatMessageDto> SendMessage(int conversationId, string? body, string? attachmentId)
    {
        var me = Me;
        if (!_limiter.Allow($"msg:{me}", 8, TimeSpan.FromSeconds(5)) || !_limiter.Allow($"msgm:{me}", 60, TimeSpan.FromMinutes(1)))
        {
            throw new HubException("Cok hizli mesaj gonderiyorsun. Biraz bekle.");
        }

        var conv = await _db.ChatConversations.FirstOrDefaultAsync(x => x.Id == conversationId);
        if (conv is null || !await _chat.IsMemberAsync(conversationId, me))
        {
            throw new HubException("Bu sohbete erisimin yok.");
        }

        var members = await _chat.MemberIdsAsync(conversationId);
        if (!conv.IsGroup)
        {
            var other = members.FirstOrDefault(x => x != me);
            if (other == 0 || !await _chat.AreFriendsAsync(me, other))
            {
                throw new HubException("Mesajlasmak icin arkadas olmaniz gerekiyor.");
            }
        }

        var text = ChatService.CleanBody(body);
        Guid? attId = null;
        ChatAttachment? att = null;
        if (!string.IsNullOrWhiteSpace(attachmentId))
        {
            if (!Guid.TryParse(attachmentId, out var g))
            {
                throw new HubException("Gecersiz dosya.");
            }

            att = await _db.ChatAttachments.AsNoTracking()
                .Where(x => x.Id == g && x.ConversationId == conversationId && x.UploaderId == me)
                .Select(x => new ChatAttachment { Id = x.Id, Width = x.Width, Height = x.Height })
                .FirstOrDefaultAsync();
            if (att is null || await _db.ChatMessages.AnyAsync(x => x.AttachmentId == g))
            {
                throw new HubException("Gecersiz dosya.");
            }

            attId = g;
        }

        if (text.Length == 0 && attId is null)
        {
            throw new HubException("Bos mesaj gonderilemez.");
        }

        var msg = new ChatMessage { ConversationId = conversationId, SenderId = me, Body = text, AttachmentId = attId };
        _db.ChatMessages.Add(msg);
        conv.LastMessageAt = msg.CreatedAt;
        await _db.SaveChangesAsync();

        await _db.ChatMembers
            .Where(x => x.ConversationId == conversationId && x.UserId == me)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastReadMessageId, msg.Id));

        var dto = ChatService.ToDto(msg, att);
        await Clients.Users(Ids(members)).SendAsync("message", dto);
        return dto;
    }

    public async Task EditMessage(long messageId, string? body)
    {
        var me = Me;
        if (!_limiter.Allow($"edit:{me}", 20, TimeSpan.FromMinutes(1)))
        {
            throw new HubException("Cok hizli.");
        }

        var msg = await _db.ChatMessages.FirstOrDefaultAsync(x => x.Id == messageId && x.SenderId == me && x.DeletedAt == null && x.Kind == ChatMessageKind.Text);
        if (msg is null)
        {
            throw new HubException("Mesaj bulunamadi.");
        }

        var text = ChatService.CleanBody(body);
        if (text.Length == 0 && msg.AttachmentId is null)
        {
            throw new HubException("Bos mesaj olamaz.");
        }

        msg.Body = text;
        msg.EditedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        var members = await _chat.MemberIdsAsync(msg.ConversationId);
        await Clients.Users(Ids(members)).SendAsync("messageUpdated", (await _chat.ToDtosAsync(new List<ChatMessage> { msg }))[0]);
    }

    public async Task DeleteMessage(long messageId)
    {
        var me = Me;
        var msg = await _db.ChatMessages.FirstOrDefaultAsync(x => x.Id == messageId && x.SenderId == me && x.DeletedAt == null && x.Kind == ChatMessageKind.Text);
        if (msg is null)
        {
            throw new HubException("Mesaj bulunamadi.");
        }

        msg.DeletedAt = DateTime.UtcNow;
        msg.Body = string.Empty;
        if (msg.AttachmentId is not null)
        {
            var attId = msg.AttachmentId;
            msg.AttachmentId = null;
            await _db.ChatAttachments.Where(x => x.Id == attId).ExecuteDeleteAsync();
        }

        await _db.SaveChangesAsync();
        var members = await _chat.MemberIdsAsync(msg.ConversationId);
        await Clients.Users(Ids(members)).SendAsync("messageUpdated", ChatService.ToDto(msg));
    }

    public async Task Typing(int conversationId)
    {
        var me = Me;
        if (!_limiter.Allow($"typing:{me}", 30, TimeSpan.FromMinutes(1)) || !await _chat.IsMemberAsync(conversationId, me))
        {
            return;
        }

        var members = await _chat.MemberIdsAsync(conversationId);
        await Clients.Users(Ids(members.Where(x => x != me))).SendAsync("typing", conversationId, me);
    }

    public async Task MarkRead(int conversationId, long messageId)
    {
        var me = Me;
        // Sadece bu sohbete ait bir mesaj numarasi kabul edilir
        if (!await _db.ChatMessages.AnyAsync(m => m.Id == messageId && m.ConversationId == conversationId))
        {
            return;
        }

        var updated = await _db.ChatMembers
            .Where(x => x.ConversationId == conversationId && x.UserId == me && x.LastReadMessageId < messageId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastReadMessageId, messageId));
        if (updated > 0)
        {
            var members = await _chat.MemberIdsAsync(conversationId);
            await Clients.Users(Ids(members)).SendAsync("read", conversationId, me, messageId);
        }
    }

    // ------------------------------------------------------------------
    // Sesli / goruntulu arama (WebRTC sinyallesme)
    // ------------------------------------------------------------------

    public async Task<object> JoinCall(int conversationId)
    {
        var me = Me;
        if (!_limiter.Allow($"call:{me}", 20, TimeSpan.FromMinutes(1)))
        {
            throw new HubException("Cok hizli.");
        }

        if (!await _chat.IsMemberAsync(conversationId, me))
        {
            throw new HubException("Bu sohbete erisimin yok.");
        }

        var (ok, wasEmpty, left) = _calls.Join(conversationId, me, Context.ConnectionId);
        if (left is not null)
        {
            await _livekit.RemoveAsync(left.Value, me);
            await BroadcastCallAsync(left.Value);
        }

        if (!ok)
        {
            throw new HubException($"Arama dolu (en fazla {CallManager.MaxParticipants} kisi).");
        }

        await BroadcastCallAsync(conversationId);

        if (wasEmpty)
        {
            var members = await _chat.MemberIdsAsync(conversationId);
            await Clients.Users(Ids(members.Where(x => x != me))).SendAsync("ring", conversationId, me);
        }

        return new
        {
            participants = _calls.Participants(conversationId),
            iceServers = _turn.IceServers(me),
            // Varsa grup aramasi LiveKit (SFU) uzerinden; yoksa tarayicilar dogrudan baglanir
            livekit = _livekit.JoinInfo(conversationId, me, Context.User?.Identity?.Name ?? me.ToString())
        };
    }

    public async Task LeaveCall()
    {
        var me = Me;
        var left = _calls.Leave(me, Context.ConnectionId);
        if (left is not null)
        {
            await _livekit.RemoveAsync(left.Value, me);
            await BroadcastCallAsync(left.Value);
        }
    }

    public async Task UpdateCallState(bool muted, bool deafened, bool video, bool screen)
    {
        var me = Me;
        var room = _calls.RoomOf(me);
        var p = room is null ? null : _calls.Get(room.Value, me);
        if (p is null || p.ConnectionId != Context.ConnectionId)
        {
            return;
        }

        p.Muted = muted;
        p.Deafened = deafened;
        p.Video = video;
        p.Screen = screen;
        await BroadcastCallAsync(room!.Value);
    }

    /// <summary>WebRTC teklif/cevap/ICE bilgisini ayni aramadaki baska bir kisiye iletir.</summary>
    public async Task Signal(int toUserId, string payload)
    {
        var me = Me;
        if (string.IsNullOrEmpty(payload) || payload.Length > MaxSignalLength)
        {
            return;
        }

        if (!_limiter.Allow($"sig:{me}", 400, TimeSpan.FromMinutes(1)))
        {
            return;
        }

        var room = _calls.RoomOf(me);
        if (room is null || !_calls.InSameRoom(me, toUserId))
        {
            return;
        }

        var mine = _calls.Get(room.Value, me);
        var target = _calls.Get(room.Value, toUserId);
        if (mine is null || target is null || mine.ConnectionId != Context.ConnectionId)
        {
            return;
        }

        await Clients.Client(target.ConnectionId).SendAsync("signal", me, payload);
    }

    private async Task BroadcastCallAsync(int conversationId)
    {
        var members = await _chat.MemberIdsAsync(conversationId);
        await Clients.Users(Ids(members)).SendAsync("call", conversationId, _calls.Participants(conversationId));
    }
}
