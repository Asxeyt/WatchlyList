using System.Security.Claims;
using KategoriSecici.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace KategoriSecici.Services;

/// <summary>Ust menudeki yuvarlak avatar icin kullanicinin profil fotosu (kisa sureli onbellekli).</summary>
public class NavAvatarService
{
    public record Avatar(string Url, double Zoom, int PosX, int PosY);

    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;

    public NavAvatarService(AppDbContext db, IMemoryCache cache)
    {
        _db = db;
        _cache = cache;
    }

    private static string Key(int id) => "navavatar:" + id;

    public static void Invalidate(IMemoryCache cache, int userId) => cache.Remove(Key(userId));

    public async Task<Avatar?> GetAsync(ClaimsPrincipal user)
    {
        if (!int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            return null;
        }

        return await _cache.GetOrCreateAsync(Key(id), async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            var u = await _db.AppUsers.AsNoTracking().Where(x => x.Id == id)
                .Select(x => new { x.AvatarImagePath, x.AvatarZoom, x.AvatarPosX, x.AvatarPosY })
                .FirstOrDefaultAsync();
            if (u is null) return null;
            var url = u.AvatarImagePath;
            if (string.IsNullOrWhiteSpace(url))
            {
                var m = await _db.AppUserMedias.AsNoTracking().Where(x => x.AppUserId == id && x.AvatarBytes != null)
                    .Select(x => (DateTime?)x.UpdatedAt).FirstOrDefaultAsync();
                if (m is null) return null;
                url = $"/Account/ProfileMedia?userId={id}&type=avatar&v={new DateTimeOffset(DateTime.SpecifyKind(m.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()}";
            }
            return new Avatar(url, u.AvatarZoom <= 0 ? 1.0 : u.AvatarZoom, Math.Clamp(u.AvatarPosX, 0, 100), Math.Clamp(u.AvatarPosY, 0, 100));
        });
    }
}
