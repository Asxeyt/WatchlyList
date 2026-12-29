using System.Security.Claims;
using KategoriSecici.Data;
using KategoriSecici.Hubs;
using KategoriSecici.Models;
using KategoriSecici.Services;
using KategoriSecici.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Controllers;

/// <summary>
/// Profil sayfalari, arkadaslik ve yazili sohbet.
///   /u/{kullaniciadi}       herkesin profili (bio, istatistikler, listeler)
///   /Social/Users?q=        kullanici arama
///   /Social/Friends         arkadaslar + istekler
///   /Social/Messages        sohbetler
///   /Social/Chat/{kullanici} sohbet ekrani (sadece arkadaslar mesajlasabilir)
/// </summary>
[Authorize]
public class SocialController : Controller
{
    private const int MaxBioLength = 500;
    private const int MaxMessageLength = 2000;

    private readonly AppDbContext _db;
    private readonly ChatService _chat;
    private readonly IHubContext<ChatHub> _hub;

    public SocialController(AppDbContext db, ChatService chat, IHubContext<ChatHub> hub)
    {
        _db = db;
        _chat = chat;
        _hub = hub;
    }

    // ------------------------------------------------------------------
    // Profil
    // ------------------------------------------------------------------

    [HttpGet("/u/{userName}")]
    public async Task<IActionResult> UserProfile(string userName, string lang = "tr")
    {
        lang = NormalizeLang(lang);
        var me = MyId();
        var user = await FindUserAsync(userName);
        if (user is null)
        {
            return NotFound();
        }

        var isOwner = user.Id == me;
        var (state, friendshipId) = isOwner ? (FriendState.None, (int?)null) : await GetFriendStateAsync(me, user.Id);

        var items = await _db.MedyaOgeleri.AsNoTracking()
            .Where(x => x.AppUserId == user.Id)
            .OrderByDescending(x => x.OlusturmaTarihi)
            .ToListAsync();

        var media = await _db.AppUserMedias.AsNoTracking()
            .Where(x => x.AppUserId == user.Id)
            .Select(x => new { HasAvatar = x.AvatarBytes != null, HasCover = x.CoverBytes != null, x.UpdatedAt })
            .FirstOrDefaultAsync();

        var friendIds = await FriendIdsQuery(user.Id).ToListAsync();
        var friendsPreview = await BuildCardsAsync(friendIds.Take(12).ToList(), me);

        var watched = items.Where(x => x.Izlendi).ToList();
        int CountFor(MedyaKategori k) => watched.Count(x => x.Kategori == k);
        MedyaOgesi? Muk(MedyaKategori k) => watched.Where(x => x.Kategori == k && x.DegerlendirmeSeviyesi == 6)
            .OrderByDescending(x => x.OlusturmaTarihi).FirstOrDefault();

        var vm = new ProfileViewModel
        {
            Lang = lang,
            UserId = user.Id,
            UserName = user.UserName,
            DisplayName = user.UserName,
            Bio = user.Bio,
            JoinedAt = user.CreatedAt,
            IsOwner = isOwner,
            FriendState = state,
            FriendshipId = friendshipId,
            FriendCount = friendIds.Count,
            FriendsPreview = friendsPreview,
            CoverImagePath = !string.IsNullOrWhiteSpace(user.CoverImagePath) ? user.CoverImagePath
                : media?.HasCover == true ? MediaUrl(user.Id, "cover", media.UpdatedAt) : null,
            AvatarImagePath = !string.IsNullOrWhiteSpace(user.AvatarImagePath) ? user.AvatarImagePath
                : media?.HasAvatar == true ? MediaUrl(user.Id, "avatar", media.UpdatedAt) : null,
            AvatarZoom = user.AvatarZoom <= 0 ? 1.0 : user.AvatarZoom,
            AvatarPosX = Math.Clamp(user.AvatarPosX, 0, 100),
            AvatarPosY = Math.Clamp(user.AvatarPosY, 0, 100),
            AnimeCount = CountFor(MedyaKategori.Anime),
            MangaCount = CountFor(MedyaKategori.Manga),
            KitapCount = CountFor(MedyaKategori.Kitap),
            DiziCount = CountFor(MedyaKategori.Dizi),
            FilmCount = CountFor(MedyaKategori.Film),
            OyunCount = CountFor(MedyaKategori.Oyun),
            CizgiFilmCount = CountFor(MedyaKategori.CizgiFilm),
            CizgiRomanCount = CountFor(MedyaKategori.CizgiRoman),
            WebtoonCount = CountFor(MedyaKategori.Webtoon),
            MukItems = Enum.GetValues<MedyaKategori>()
                .Select(k => (k, item: Muk(k)))
                .Where(x => x.item is not null)
                .ToDictionary(x => x.k, x => x.item!),
            AnimeMuk = Muk(MedyaKategori.Anime)?.Ad ?? "-",
            AnimeMukPoster = Muk(MedyaKategori.Anime)?.PosterUrl,
            MangaMuk = Muk(MedyaKategori.Manga)?.Ad ?? "-",
            MangaMukPoster = Muk(MedyaKategori.Manga)?.PosterUrl,
            KitapMuk = Muk(MedyaKategori.Kitap)?.Ad ?? "-",
            KitapMukPoster = Muk(MedyaKategori.Kitap)?.PosterUrl,
            DiziMuk = Muk(MedyaKategori.Dizi)?.Ad ?? "-",
            DiziMukPoster = Muk(MedyaKategori.Dizi)?.PosterUrl,
            FilmMuk = Muk(MedyaKategori.Film)?.Ad ?? "-",
            FilmMukPoster = Muk(MedyaKategori.Film)?.PosterUrl,
            OyunMuk = Muk(MedyaKategori.Oyun)?.Ad ?? "-",
            OyunMukPoster = Muk(MedyaKategori.Oyun)?.PosterUrl,
            CizgiFilmMuk = Muk(MedyaKategori.CizgiFilm)?.Ad ?? "-",
            CizgiFilmMukPoster = Muk(MedyaKategori.CizgiFilm)?.PosterUrl,
            CizgiRomanMuk = Muk(MedyaKategori.CizgiRoman)?.Ad ?? "-",
            CizgiRomanMukPoster = Muk(MedyaKategori.CizgiRoman)?.PosterUrl,
            WebtoonMuk = Muk(MedyaKategori.Webtoon)?.Ad ?? "-",
            WebtoonMukPoster = Muk(MedyaKategori.Webtoon)?.PosterUrl,
            Lists = items
                .GroupBy(x => x.Kategori)
                .OrderBy(g => (int)g.Key)
                .Select(g => new ProfileListGroup { Kategori = g.Key, Items = g.ToList() })
                .ToList()
        };

        ViewData["Lang"] = lang;
        ViewData["BodyClass"] = "profile-page";
        return View(vm);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBio(string? bio, string lang = "tr")
    {
        var user = await _db.AppUsers.FirstOrDefaultAsync(x => x.Id == MyId());
        if (user is null)
        {
            return RedirectToAction("Login", "Account");
        }

        bio = (bio ?? string.Empty).Replace("\r\n", "\n").Trim();
        user.Bio = bio.Length == 0 ? null : (bio.Length > MaxBioLength ? bio[..MaxBioLength] : bio);
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(UserProfile), new { userName = user.UserName, lang = NormalizeLang(lang) });
    }

    // ------------------------------------------------------------------
    // Kullanici arama + arkadaslar
    // ------------------------------------------------------------------

    // Eski sayfalar artik Sohbet ekraninda (Discord benzeri) birlesti
    [HttpGet]
    public IActionResult Users(string? q, string lang = "tr") => Redirect(SohbetUrl(lang));

    [HttpGet]
    public IActionResult Friends(string lang = "tr") => Redirect(SohbetUrl(lang));

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> AddFriend(string userName, string lang = "tr", string? returnUrl = null)
    {
        var me = MyId();
        var other = await FindUserAsync(userName);
        if (other is not null && other.Id != me)
        {
            var existing = await _db.Friendships.FirstOrDefaultAsync(x =>
                (x.RequesterId == me && x.AddresseeId == other.Id) ||
                (x.RequesterId == other.Id && x.AddresseeId == me));

            if (existing is null)
            {
                _db.Friendships.Add(new Friendship { RequesterId = me, AddresseeId = other.Id });
            }
            else if (existing.Status == FriendshipStatus.Pending && existing.AddresseeId == me)
            {
                // Karsi taraf zaten istek gondermis -> "Arkadas ekle" kabul etmek demek
                existing.Status = FriendshipStatus.Accepted;
                existing.RespondedAt = DateTime.UtcNow;
            }

            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Iki taraf ayni anda istek gonderdi; benzersiz indeks yakaladi, sorun yok.
            }

            await NotifyFriendsChangedAsync(me, other.Id);
        }

        return BackTo(returnUrl, lang);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AcceptFriend(int id, string lang = "tr", string? returnUrl = null)
    {
        var me = MyId();
        var request = await _db.Friendships.FirstOrDefaultAsync(x => x.Id == id && x.AddresseeId == me && x.Status == FriendshipStatus.Pending);
        if (request is not null)
        {
            request.Status = FriendshipStatus.Accepted;
            request.RespondedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            await NotifyFriendsChangedAsync(me, request.RequesterId);
        }

        return BackTo(returnUrl, lang);
    }

    /// <summary>Istegi reddet, gonderilen istegi geri cek veya arkadasliktan cikar.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveFriend(int id, string lang = "tr", string? returnUrl = null)
    {
        var me = MyId();
        var row = await _db.Friendships.FirstOrDefaultAsync(x => x.Id == id && (x.RequesterId == me || x.AddresseeId == me));
        if (row is not null)
        {
            _db.Friendships.Remove(row);
            await _db.SaveChangesAsync();
            await NotifyFriendsChangedAsync(row.RequesterId, row.AddresseeId);
        }

        return BackTo(returnUrl, lang);
    }

    // ------------------------------------------------------------------
    // Mesajlar
    // ------------------------------------------------------------------

    [HttpGet]
    public IActionResult Messages(string lang = "tr") => Redirect(SohbetUrl(lang));

    [HttpGet("/Social/Chat/{userName}")]
    public IActionResult Chat(string userName, string lang = "tr") =>
        Redirect($"/Sohbet/Dm/{Uri.EscapeDataString(userName ?? string.Empty)}" + (NormalizeLang(lang) == "en" ? "?lang=en" : string.Empty));

    private static string SohbetUrl(string? lang) => "/Sohbet" + (NormalizeLang(lang) == "en" ? "?lang=en" : string.Empty);

    /// <summary>Ust menudeki rozetler icin: okunmamis mesaj + bekleyen arkadaslik istegi sayisi.</summary>
    [HttpGet]
    public async Task<IActionResult> Badges()
    {
        var me = MyId();
        var unread = await _chat.TotalUnreadAsync(me);
        var requests = await _db.Friendships.CountAsync(x => x.AddresseeId == me && x.Status == FriendshipStatus.Pending);
        return Json(new { unread, requests, chat = unread + requests });
    }

    // ------------------------------------------------------------------
    // Yardimcilar
    // ------------------------------------------------------------------

    /// <summary>Acik sohbet ekranlari arkadas listesini hemen yenilesin.</summary>
    private Task NotifyFriendsChangedAsync(int a, int b) =>
        _hub.Clients.Users(new[] { a.ToString(), b.ToString() }).SendAsync("friends");

    private int MyId() => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private async Task<AppUser?> FindUserAsync(string? userName)
    {
        var name = (userName ?? string.Empty).Trim().ToLower();
        if (name.Length == 0)
        {
            return null;
        }

        return await _db.AppUsers.AsNoTracking().FirstOrDefaultAsync(x => x.UserName.ToLower() == name);
    }

    private IQueryable<int> FriendIdsQuery(int userId) =>
        _db.Friendships.AsNoTracking()
            .Where(x => x.Status == FriendshipStatus.Accepted && (x.RequesterId == userId || x.AddresseeId == userId))
            .Select(x => x.RequesterId == userId ? x.AddresseeId : x.RequesterId);

    private async Task<(FriendState State, int? FriendshipId)> GetFriendStateAsync(int me, int other)
    {
        var row = await _db.Friendships.AsNoTracking().FirstOrDefaultAsync(x =>
            (x.RequesterId == me && x.AddresseeId == other) ||
            (x.RequesterId == other && x.AddresseeId == me));

        if (row is null)
        {
            return (FriendState.None, null);
        }

        if (row.Status == FriendshipStatus.Accepted)
        {
            return (FriendState.Friends, row.Id);
        }

        return (row.RequesterId == me ? FriendState.RequestSent : FriendState.RequestReceived, row.Id);
    }

    private async Task<List<UserCardViewModel>> BuildCardsAsync(List<int> ids, int me)
    {
        if (ids.Count == 0)
        {
            return new List<UserCardViewModel>();
        }

        var users = await _db.AppUsers.AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, x.UserName, x.Bio, x.AvatarImagePath })
            .ToListAsync();

        var mediaTimes = await _db.AppUserMedias.AsNoTracking()
            .Where(x => ids.Contains(x.AppUserId) && x.AvatarBytes != null)
            .Select(x => new { x.AppUserId, x.UpdatedAt })
            .ToDictionaryAsync(x => x.AppUserId, x => x.UpdatedAt);

        var relations = await _db.Friendships.AsNoTracking()
            .Where(x => (x.RequesterId == me && ids.Contains(x.AddresseeId)) || (x.AddresseeId == me && ids.Contains(x.RequesterId)))
            .ToListAsync();

        var byId = users.ToDictionary(x => x.Id);
        var result = new List<UserCardViewModel>();
        foreach (var id in ids)
        {
            if (!byId.TryGetValue(id, out var u))
            {
                continue;
            }

            var rel = relations.FirstOrDefault(r => r.RequesterId == id || r.AddresseeId == id);
            var state = rel is null ? FriendState.None
                : rel.Status == FriendshipStatus.Accepted ? FriendState.Friends
                : rel.RequesterId == me ? FriendState.RequestSent : FriendState.RequestReceived;

            result.Add(new UserCardViewModel
            {
                Id = u.Id,
                UserName = u.UserName,
                Bio = u.Bio,
                AvatarUrl = !string.IsNullOrWhiteSpace(u.AvatarImagePath) ? u.AvatarImagePath
                    : mediaTimes.TryGetValue(u.Id, out var t) ? MediaUrl(u.Id, "avatar", t) : null,
                State = id == me ? FriendState.None : state,
                FriendshipId = rel?.Id
            });
        }

        return result;
    }

    private static string MediaUrl(int userId, string type, DateTime updatedAt) =>
        $"/Account/ProfileMedia?userId={userId}&type={type}&v={new DateTimeOffset(DateTime.SpecifyKind(updatedAt, DateTimeKind.Utc)).ToUnixTimeSeconds()}";

    private IActionResult BackTo(string? returnUrl, string lang)
    {
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }

        return RedirectToAction(nameof(Friends), new { lang = NormalizeLang(lang) });
    }

    private static string NormalizeLang(string? lang) =>
        string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
}
