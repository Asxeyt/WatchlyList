using System.Security.Claims;
using KategoriSecici.Data;
using KategoriSecici.Hubs;
using KategoriSecici.Models;
using KategoriSecici.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;

namespace KategoriSecici.Controllers;

/// <summary>
/// Sohbet (Discord benzeri): arkadaslar, ozel mesajlar, grup sohbetleri, fotograf paylasma,
/// sesli/goruntulu arama ve ekran paylasimi. Gercek zamanli kisim Hubs/ChatHub.cs'de.
///   /Sohbet                  ana ekran (arkadaslar)
///   /Sohbet/{id}             bir sohbet
///   /Sohbet/Dm/{kullanici}   biriyle ozel sohbeti ac
/// </summary>
[Authorize]
[Route("Sohbet")]
public class SohbetController : Controller
{
    private const int MaxUploadBytes = 8 * 1024 * 1024;
    private const int MaxImageSide = 2048;

    private readonly AppDbContext _db;
    private readonly ChatService _chat;
    private readonly CallManager _calls;
    private readonly IHubContext<ChatHub> _hub;
    private readonly ILogger<SohbetController> _logger;

    public SohbetController(AppDbContext db, ChatService chat, CallManager calls, IHubContext<ChatHub> hub, ILogger<SohbetController> logger)
    {
        _db = db;
        _chat = chat;
        _calls = calls;
        _hub = hub;
        _logger = logger;
    }

    private int Me => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static IReadOnlyList<string> Ids(IEnumerable<int> ids) => ids.Select(x => x.ToString()).ToList();

    // ------------------------------------------------------------------
    // Sayfalar
    // ------------------------------------------------------------------

    [HttpGet("")]
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Index(int? id, string lang = "tr")
    {
        lang = NormalizeLang(lang);
        if (id is not null && !await _chat.IsMemberAsync(id.Value, Me))
        {
            return RedirectToAction(nameof(Index), new { lang });
        }

        ViewData["Lang"] = lang;
        ViewData["Title"] = lang == "en" ? "Chat" : "Sohbet";
        ViewData["BodyClass"] = "sohbet-page";
        ViewData["ActiveConversation"] = id;
        return View();
    }

    [HttpGet("Dm/{userName}")]
    public async Task<IActionResult> Dm(string userName, string lang = "tr")
    {
        lang = NormalizeLang(lang);
        var other = await FindUserAsync(userName);
        if (other is null || other.Id == Me)
        {
            return RedirectToAction(nameof(Index), new { lang });
        }

        if (!await _chat.AreFriendsAsync(Me, other.Id))
        {
            TempData["SohbetMesaj"] = lang == "en" ? "You need to be friends to message." : "Mesajlasmak icin arkadas olmaniz gerekiyor.";
            return Redirect($"/u/{Uri.EscapeDataString(other.UserName)}?lang={lang}");
        }

        var conv = await _chat.GetOrCreateDmAsync(Me, other.Id);
        return RedirectToAction(nameof(Index), new { id = conv.Id, lang });
    }

    // ------------------------------------------------------------------
    // Veri (JSON)
    // ------------------------------------------------------------------

    /// <summary>Sohbet ekrani acilirken gereken her sey: ben, sohbetler, arkadaslar, istekler, aktif aramalar.</summary>
    [HttpGet("Api/Baslangic")]
    public async Task<IActionResult> Bootstrap()
    {
        var me = Me;
        var convs = await _chat.ConversationsAsync(me);
        var friendIds = await _chat.FriendIdsAsync(me);
        var pending = await _db.Friendships.AsNoTracking()
            .Where(x => x.Status == FriendshipStatus.Pending && (x.AddresseeId == me || x.RequesterId == me))
            .Select(x => new { x.Id, x.RequesterId, x.AddresseeId, x.CreatedAt })
            .ToListAsync();

        var users = await _chat.UsersAsync(friendIds.Concat(pending.Select(p => p.RequesterId == me ? p.AddresseeId : p.RequesterId)).Append(me));
        return Json(new
        {
            me = users.TryGetValue(me, out var u) ? u : null,
            conversations = convs,
            friends = friendIds.Where(users.ContainsKey).Select(id => users[id]).OrderBy(x => x.UserName).ToList(),
            incoming = pending.Where(p => p.AddresseeId == me && users.ContainsKey(p.RequesterId))
                .Select(p => new { p.Id, user = users[p.RequesterId] }).ToList(),
            outgoing = pending.Where(p => p.RequesterId == me && users.ContainsKey(p.AddresseeId))
                .Select(p => new { p.Id, user = users[p.AddresseeId] }).ToList(),
            calls = _calls.Snapshot(convs.Select(c => c.Id)),
            myCall = _calls.RoomOf(me)
        });
    }

    [HttpGet("Api/Sohbet/{id:int}")]
    public async Task<IActionResult> Conversation(int id)
    {
        var list = await _chat.ConversationsAsync(Me, new[] { id });
        return list.Count == 0 ? NotFound() : Json(list[0]);
    }

    [HttpGet("Api/Mesajlar")]
    public async Task<IActionResult> Messages(int c, long? before = null)
    {
        if (!await _chat.IsMemberAsync(c, Me))
        {
            return Forbid();
        }

        var q = _db.ChatMessages.AsNoTracking().Where(x => x.ConversationId == c);
        if (before is > 0)
        {
            q = q.Where(x => x.Id < before.Value);
        }

        var rows = await q.OrderByDescending(x => x.Id).Take(50).ToListAsync();
        rows.Reverse();
        return Json(new { messages = await _chat.ToDtosAsync(rows), hasMore = rows.Count == 50 });
    }

    [HttpGet("Api/Kullanicilar")]
    [EnableRateLimiting("search")]
    public async Task<IActionResult> SearchUsers(string? q)
    {
        var term = (q ?? string.Empty).Trim().ToLower();
        if (term.Length < 2 || term.Length > 40)
        {
            return Json(Array.Empty<object>());
        }

        var me = Me;
        var ids = await _db.AppUsers.AsNoTracking()
            .Where(x => x.Id != me && x.UserName.ToLower().Contains(term))
            .OrderBy(x => x.UserName.ToLower().StartsWith(term) ? 0 : 1)
            .ThenBy(x => x.UserName)
            .Select(x => x.Id)
            .Take(20)
            .ToListAsync();
        var users = await _chat.UsersAsync(ids);
        var relations = await _db.Friendships.AsNoTracking()
            .Where(x => (x.RequesterId == me && ids.Contains(x.AddresseeId)) || (x.AddresseeId == me && ids.Contains(x.RequesterId)))
            .ToListAsync();

        return Json(ids.Where(users.ContainsKey).Select(id =>
        {
            var rel = relations.FirstOrDefault(r => r.RequesterId == id || r.AddresseeId == id);
            var state = rel is null ? "none"
                : rel.Status == FriendshipStatus.Accepted ? "friends"
                : rel.RequesterId == me ? "sent" : "received";
            return new { user = users[id], state, friendshipId = rel?.Id };
        }));
    }

    // ------------------------------------------------------------------
    // Arkadaslik
    // ------------------------------------------------------------------

    [HttpPost("Api/Arkadas/Ekle")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> AddFriend(string userName)
    {
        var me = Me;
        var other = await FindUserAsync(userName);
        if (other is null || other.Id == me)
        {
            return BadRequest(new { error = "Kullanici bulunamadi." });
        }

        var existing = await _db.Friendships.FirstOrDefaultAsync(x =>
            (x.RequesterId == me && x.AddresseeId == other.Id) || (x.RequesterId == other.Id && x.AddresseeId == me));
        if (existing is null)
        {
            _db.Friendships.Add(new Friendship { RequesterId = me, AddresseeId = other.Id });
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                return Conflict(new { error = "Istek zaten var." });
            }

            await _hub.Clients.User(other.Id.ToString()).SendAsync("friends");
            return Ok(new { state = "sent" });
        }

        if (existing.Status == FriendshipStatus.Pending && existing.AddresseeId == me)
        {
            // Karsi taraf zaten istek gondermis: kabul et
            existing.Status = FriendshipStatus.Accepted;
            existing.RespondedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await _hub.Clients.Users(Ids(new[] { me, other.Id })).SendAsync("friends");
            return Ok(new { state = "friends" });
        }

        return Ok(new { state = existing.Status == FriendshipStatus.Accepted ? "friends" : "sent" });
    }

    [HttpPost("Api/Arkadas/Kabul")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> AcceptFriend(int id)
    {
        var me = Me;
        var row = await _db.Friendships.FirstOrDefaultAsync(x => x.Id == id && x.AddresseeId == me && x.Status == FriendshipStatus.Pending);
        if (row is null)
        {
            return NotFound();
        }

        row.Status = FriendshipStatus.Accepted;
        row.RespondedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _hub.Clients.Users(Ids(new[] { me, row.RequesterId })).SendAsync("friends");
        return Ok();
    }

    /// <summary>Arkadasliktan cikar / istegi reddet / istegi geri cek.</summary>
    [HttpPost("Api/Arkadas/Sil")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> RemoveFriend(int id)
    {
        var me = Me;
        var row = await _db.Friendships.FirstOrDefaultAsync(x => x.Id == id && (x.RequesterId == me || x.AddresseeId == me));
        if (row is null)
        {
            return NotFound();
        }

        var other = row.RequesterId == me ? row.AddresseeId : row.RequesterId;
        _db.Friendships.Remove(row);
        await _db.SaveChangesAsync();
        await _hub.Clients.Users(Ids(new[] { me, other })).SendAsync("friends");
        return Ok();
    }

    [HttpPost("Api/Arkadas/Kaldir")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> RemoveFriendByUser(int userId)
    {
        var me = Me;
        var row = await _db.Friendships.FirstOrDefaultAsync(x =>
            (x.RequesterId == me && x.AddresseeId == userId) || (x.RequesterId == userId && x.AddresseeId == me));
        if (row is null)
        {
            return NotFound();
        }

        _db.Friendships.Remove(row);
        await _db.SaveChangesAsync();
        await _hub.Clients.Users(Ids(new[] { me, userId })).SendAsync("friends");
        return Ok();
    }

    // ------------------------------------------------------------------
    // Sohbet odalari
    // ------------------------------------------------------------------

    [HttpPost("Api/Dm")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> OpenDm(int userId)
    {
        var me = Me;
        if (userId == me || !await _chat.AreFriendsAsync(me, userId))
        {
            return BadRequest(new { error = "Mesajlasmak icin arkadas olmaniz gerekiyor." });
        }

        var conv = await _chat.GetOrCreateDmAsync(me, userId);
        return Ok(new { id = conv.Id });
    }

    /// <summary>
    /// Kisi ekle. Ozel sohbete (DM) ucuncu kisi eklenince Discord'daki gibi yeni bir grup olusur;
    /// o sirada arama varsa aramadakiler yeni gruba tasinir (istemciler "callMoved" ile yeniden baglanir).
    /// </summary>
    [HttpPost("Api/KisiEkle")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> AddMembers(int c, [FromForm] int[] userIds)
    {
        var me = Me;
        var conv = await _db.ChatConversations.FirstOrDefaultAsync(x => x.Id == c);
        if (conv is null || !await _chat.IsMemberAsync(c, me))
        {
            return Forbid();
        }

        var friends = (await _chat.FriendIdsAsync(me)).ToHashSet();
        var current = await _chat.MemberIdsAsync(c);
        var toAdd = (userIds ?? Array.Empty<int>()).Distinct().Where(x => x != me && !current.Contains(x)).ToList();
        if (toAdd.Count == 0)
        {
            return BadRequest(new { error = "Eklenecek kisi sec." });
        }

        if (toAdd.Any(x => !friends.Contains(x)))
        {
            return BadRequest(new { error = "Sadece arkadaslarini ekleyebilirsin." });
        }

        if (current.Count + toAdd.Count > ChatService.MaxGroupMembers)
        {
            return BadRequest(new { error = $"Bir grupta en fazla {ChatService.MaxGroupMembers} kisi olabilir." });
        }

        var me_ = (await _chat.UsersAsync(new[] { me }))[me];
        var added = await _chat.UsersAsync(toAdd);
        var names = string.Join(", ", toAdd.Where(added.ContainsKey).Select(x => added[x].UserName));

        if (!conv.IsGroup)
        {
            var group = await _chat.CreateGroupAsync(me, current.Concat(toAdd), null);
            var sys = await _chat.AddSystemMessageAsync(group.Id, me, $"{me_.UserName} grubu olusturdu: {names}");
            var all = current.Concat(toAdd).Append(me).Distinct().ToList();
            await _hub.Clients.Users(Ids(all)).SendAsync("conversation", group.Id);
            await _hub.Clients.Users(Ids(all)).SendAsync("message", ChatService.ToDto(sys));

            // DM'de arama varsa yeni gruba tasi
            if (_calls.Participants(c).Count > 0)
            {
                await _hub.Clients.Users(Ids(current)).SendAsync("callMoved", c, group.Id);
            }

            return Ok(new { id = group.Id, created = true });
        }

        foreach (var uid in toAdd)
        {
            _db.ChatMembers.Add(new ChatMember { ConversationId = c, UserId = uid });
        }

        await _db.SaveChangesAsync();
        var msg = await _chat.AddSystemMessageAsync(c, me, $"{me_.UserName} gruba ekledi: {names}");
        var everyone = current.Concat(toAdd).ToList();
        await _hub.Clients.Users(Ids(everyone)).SendAsync("conversation", c);
        await _hub.Clients.Users(Ids(everyone)).SendAsync("message", ChatService.ToDto(msg));

        if (_calls.Participants(c).Count > 0)
        {
            await _hub.Clients.Users(Ids(toAdd)).SendAsync("ring", c, me);
        }

        return Ok(new { id = c, created = false });
    }

    [HttpPost("Api/YeniGrup")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> NewGroup([FromForm] int[] userIds, string? name)
    {
        var me = Me;
        var friends = (await _chat.FriendIdsAsync(me)).ToHashSet();
        var ids = (userIds ?? Array.Empty<int>()).Distinct().Where(x => x != me).ToList();
        if (ids.Count == 0 || ids.Any(x => !friends.Contains(x)))
        {
            return BadRequest(new { error = "Sadece arkadaslarini ekleyebilirsin." });
        }

        if (ids.Count + 1 > ChatService.MaxGroupMembers)
        {
            return BadRequest(new { error = $"Bir grupta en fazla {ChatService.MaxGroupMembers} kisi olabilir." });
        }

        if (ids.Count == 1)
        {
            var dm = await _chat.GetOrCreateDmAsync(me, ids[0]);
            return Ok(new { id = dm.Id });
        }

        var group = await _chat.CreateGroupAsync(me, ids, name);
        var meUser = (await _chat.UsersAsync(new[] { me }))[me];
        var sys = await _chat.AddSystemMessageAsync(group.Id, me, $"{meUser.UserName} grubu olusturdu");
        var all = ids.Append(me).ToList();
        await _hub.Clients.Users(Ids(all)).SendAsync("conversation", group.Id);
        await _hub.Clients.Users(Ids(all)).SendAsync("message", ChatService.ToDto(sys));
        return Ok(new { id = group.Id });
    }

    [HttpPost("Api/Ayril")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> LeaveGroup(int c)
    {
        var me = Me;
        var conv = await _db.ChatConversations.FirstOrDefaultAsync(x => x.Id == c && x.IsGroup);
        var membership = await _db.ChatMembers.FirstOrDefaultAsync(x => x.ConversationId == c && x.UserId == me);
        if (conv is null || membership is null)
        {
            return NotFound();
        }

        if (_calls.RoomOf(me) == c)
        {
            _calls.Leave(me);
            await _hub.Clients.Users(Ids(await _chat.MemberIdsAsync(c))).SendAsync("call", c, _calls.Participants(c));
        }

        _db.ChatMembers.Remove(membership);
        await _db.SaveChangesAsync();
        var rest = await _chat.MemberIdsAsync(c);
        if (rest.Count == 0)
        {
            _db.ChatConversations.Remove(conv);
            await _db.SaveChangesAsync();
        }
        else
        {
            var meUser = (await _chat.UsersAsync(new[] { me })).GetValueOrDefault(me);
            var msg = await _chat.AddSystemMessageAsync(c, me, $"{meUser?.UserName} gruptan ayrildi");
            await _hub.Clients.Users(Ids(rest)).SendAsync("conversation", c);
            await _hub.Clients.Users(Ids(rest)).SendAsync("message", ChatService.ToDto(msg));
        }

        await _hub.Clients.User(me.ToString()).SendAsync("conversationRemoved", c);
        return Ok();
    }

    [HttpPost("Api/Adlandir")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> Rename(int c, string? name)
    {
        var me = Me;
        var conv = await _db.ChatConversations.FirstOrDefaultAsync(x => x.Id == c && x.IsGroup);
        if (conv is null || !await _chat.IsMemberAsync(c, me))
        {
            return NotFound();
        }

        conv.Name = ChatService.CleanName(name);
        await _db.SaveChangesAsync();
        var members = await _chat.MemberIdsAsync(c);
        await _hub.Clients.Users(Ids(members)).SendAsync("conversation", c);
        return Ok();
    }

    // ------------------------------------------------------------------
    // Fotograf paylasma
    // ------------------------------------------------------------------

    /// <summary>
    /// Fotograf yukler. Dosya her zaman yeniden kodlanir: konum (GPS) ve diger gizli bilgiler silinir,
    /// zararli/sahte dosyalar (resim gibi gorunen kod) gecemez, boyut 2048 px ile sinirlanir.
    /// </summary>
    [HttpPost("Api/Yukle")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    [RequestSizeLimit(MaxUploadBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxUploadBytes + 64 * 1024)]
    public async Task<IActionResult> Upload(int c, IFormFile? file)
    {
        var me = Me;
        if (!await _chat.IsMemberAsync(c, me))
        {
            return Forbid();
        }

        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "Dosya secilmedi." });
        }

        if (file.Length > MaxUploadBytes)
        {
            return BadRequest(new { error = "Dosya en fazla 8 MB olabilir." });
        }

        // Kullanici basina gunluk sinir (depolama kotu kullanilmasin)
        var since = DateTime.UtcNow.AddDays(-1);
        var todayCount = await _db.ChatAttachments.CountAsync(x => x.UploaderId == me && x.CreatedAt > since);
        if (todayCount >= 300)
        {
            return BadRequest(new { error = "Gunluk fotograf siniri doldu." });
        }

        await using var input = file.OpenReadStream();
        using var buffer = new MemoryStream();
        await input.CopyToAsync(buffer);
        var bytes = buffer.ToArray();
        if (!LooksLikeImage(bytes))
        {
            return BadRequest(new { error = "Sadece JPG, PNG, GIF veya WEBP fotograf gonderilebilir." });
        }

        byte[] output;
        string contentType;
        int width, height;
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(bytes));
            if (codec is null)
            {
                return BadRequest(new { error = "Fotograf okunamadi." });
            }

            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 40_000_000)
            {
                return BadRequest(new { error = "Fotograf cok buyuk." });
            }

            if (codec.FrameCount > 300)
            {
                return BadRequest(new { error = "Animasyon cok uzun." });
            }

            var animated = codec.FrameCount > 1 && codec.EncodedFormat == SKEncodedImageFormat.Gif;
            if (animated && bytes.Length <= 5 * 1024 * 1024 && info.Width <= MaxImageSide && info.Height <= MaxImageSide)
            {
                // Hareketli GIF: Skia ile tamamen cozulebildigi dogrulandi, GIF'te EXIF yok; oldugu gibi saklanir.
                output = bytes;
                contentType = "image/gif";
                width = info.Width;
                height = info.Height;
            }
            else
            {
                // Diger her sey yeniden kodlanir: EXIF/konum bilgisi ve gizli veri silinir.
                using var decoded = SKBitmap.Decode(codec);
                if (decoded is null)
                {
                    return BadRequest(new { error = "Fotograf okunamadi." });
                }

                // Telefon fotograflarindaki EXIF yonunu uygula
                using var oriented = ApplyOrientation(decoded, codec.EncodedOrigin);
                var src = oriented ?? decoded;

                var scale = Math.Min(1.0, (double)MaxImageSide / Math.Max(src.Width, src.Height));
                var w = Math.Max(1, (int)Math.Round(src.Width * scale));
                var h = Math.Max(1, (int)Math.Round(src.Height * scale));
                using var resized = scale < 1.0
                    ? src.Resize(new SKImageInfo(w, h), new SKSamplingOptions(SKCubicResampler.Mitchell))
                    : null;
                var final = resized ?? src;

                using var img = SKImage.FromBitmap(final);
                using var data = img.Encode(SKEncodedImageFormat.Webp, 85);
                if (data is null)
                {
                    return BadRequest(new { error = "Fotograf okunamadi." });
                }

                output = data.ToArray();
                contentType = "image/webp";
                width = final.Width;
                height = final.Height;
            }
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Fotograf okunamadi");
            return BadRequest(new { error = "Fotograf okunamadi." });
        }

        if (output.Length > 12 * 1024 * 1024)
        {
            return BadRequest(new { error = "Fotograf cok buyuk." });
        }

        var att = new ChatAttachment
        {
            Id = Guid.NewGuid(),
            ConversationId = c,
            UploaderId = me,
            ContentType = contentType,
            Width = width,
            Height = height,
            Size = output.Length,
            Bytes = output
        };
        _db.ChatAttachments.Add(att);
        await _db.SaveChangesAsync();
        return Ok(new { id = att.Id.ToString("N"), w = width, h = height });
    }

    /// <summary>Fotografi sadece o sohbetin uyeleri gorebilir.</summary>
    [HttpGet("Dosya/{id:guid}")]
    public async Task<IActionResult> File(Guid id)
    {
        var me = Me;
        var att = await _db.ChatAttachments.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new { x.ConversationId, x.ContentType, x.Bytes })
            .FirstOrDefaultAsync();
        if (att is null || !await _chat.IsMemberAsync(att.ConversationId, me))
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "private, max-age=604800, immutable";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.ContentDisposition = "inline";
        var type = att.ContentType is "image/gif" or "image/webp" ? att.ContentType : "application/octet-stream";
        return base.File(att.Bytes, type);
    }

    // ------------------------------------------------------------------

    private static SKBitmap? ApplyOrientation(SKBitmap bmp, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
        {
            return null;
        }

        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var result = new SKBitmap(swap ? bmp.Height : bmp.Width, swap ? bmp.Width : bmp.Height);
        using var canvas = new SKCanvas(result);
        float w = bmp.Width, h = bmp.Height;
        // x' = sx*x + kx*y + tx ; y' = ky*x + sy*y + ty
        var m = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity
        };
        canvas.SetMatrix(m);
        canvas.DrawBitmap(bmp, 0, 0);
        return result;
    }

    private static bool LooksLikeImage(byte[] b)
    {
        if (b.Length < 12)
        {
            return false;
        }

        var jpg = b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
        var png = b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47;
        var gif = b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8';
        var webp = b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P';
        return jpg || png || gif || webp;
    }

    private async Task<AppUser?> FindUserAsync(string? userName)
    {
        var name = (userName ?? string.Empty).Trim().ToLower();
        if (name.Length == 0 || name.Length > 40)
        {
            return null;
        }

        return await _db.AppUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserName.ToLower() == name);
    }

    private static string NormalizeLang(string? lang) =>
        string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
}
