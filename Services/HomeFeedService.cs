using System.Data.Common;
using System.Globalization;
using KategoriSecici.Data;
using KategoriSecici.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace KategoriSecici.Services;

/// <summary>Anasayfadaki tek bir eser karti.</summary>
public record HomeCard(
    long Id,
    MedyaKategori Kategori,
    string Title,
    string? Year,
    string? PosterUrl,
    string? BackdropUrl,
    string? Genres,
    string? Overview,
    string? Score);

public record HomeRow(string Title, string? Subtitle, List<HomeCard> Items, MedyaKategori? Kategori = null, int Level = 0);

/// <summary>
/// Anasayfa icerikleri:
///  - Vitrin (haftanin en populer film/dizi/animeleri, genis gorselli)
///  - Haftanin populerleri (her kategori)
///  - Yeni cikan oyunlar
///  - Kullaniciya ozel oneriler: "Cok Iyi" ve "MUK" puanladigi eserlerin turlerine gore benzer eserler
///    + "X'i sevdigin icin" satirlari. Kullanicinin listesindeki eserler hic onerilmez.
/// </summary>
public class HomeFeedService
{
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<HomeFeedService> _logger;

    public HomeFeedService(AppDbContext db, IMemoryCache cache, ILogger<HomeFeedService> logger)
    {
        _db = db;
        _cache = cache;
        _logger = logger;
    }

    public bool Enabled => _db.Database.IsNpgsql();

    private const string Columns = """
        i.id, i.kategori, i.title, i.title_tr, i.year, i.poster_url, i.backdrop_url, i.genres,
        i.overview, i.overview_tr, i.score
        """;

    // ------------------------------------------------------------------

    public async Task<List<HomeCard>> GetHeroAsync(string lang)
    {
        return await CachedAsync($"home:hero:{lang}", TimeSpan.FromMinutes(20), async () =>
        {
            var sql = $"""
                SELECT {Columns}
                  FROM catalog_items i
                 WHERE i.kategori IN (1, 4, 5) AND NOT i.is_adult AND i.trending > 0
                   AND i.backdrop_url IS NOT NULL AND i.poster_url IS NOT NULL
                   AND coalesce(i.overview_tr, i.overview, '') <> ''
                 ORDER BY i.trending DESC
                 LIMIT 8
                """;
            return await QueryAsync(sql, lang, _ => { });
        });
    }

    /// <summary>Son 4 ayda cikmis, en cok ilgi goren oyunlar (yetmezse son 1 yil).</summary>
    public async Task<List<HomeCard>> GetNewGamesAsync(string lang, int limit = 20)
    {
        return await CachedAsync($"home:newgames:{lang}", TimeSpan.FromMinutes(30), async () =>
        {
            var list = new List<HomeCard>();
            foreach (var days in new[] { 120, 365 })
            {
                var sql = $"""
                    SELECT {Columns}
                      FROM catalog_items i
                     WHERE i.kategori = 6 AND NOT i.is_adult AND i.poster_url IS NOT NULL
                       AND i.release_date IS NOT NULL
                       AND i.release_date <= current_date
                       AND i.release_date >= current_date - @days
                     ORDER BY i.popularity DESC, i.release_date DESC
                     LIMIT @n
                    """;
                list = await QueryAsync(sql, lang, cmd =>
                {
                    TranslationService.AddParam(cmd, "days", days);
                    TranslationService.AddParam(cmd, "n", limit);
                });
                if (list.Count >= 10)
                {
                    break;
                }
            }

            return list;
        });
    }

    public async Task<Dictionary<MedyaKategori, List<HomeCard>>> GetWeeklyPopularAsync(string lang, int perCategory = 18)
    {
        return await CachedAsync($"home:popular:{lang}:{perCategory}", TimeSpan.FromMinutes(15), async () =>
        {
            var sql = $"""
                SELECT c.*
                  FROM unnest(ARRAY[1,2,3,4,5,7,8,9]::smallint[]) AS k
                 CROSS JOIN LATERAL (
                    SELECT {Columns}
                      FROM (
                            (SELECT * FROM catalog_items x
                              WHERE x.kategori = k AND NOT x.is_adult AND x.trending > 0 AND x.poster_url IS NOT NULL
                              ORDER BY x.trending DESC LIMIT @n)
                            UNION
                            (SELECT * FROM catalog_items x
                              WHERE x.kategori = k AND NOT x.is_adult AND x.poster_url IS NOT NULL
                              ORDER BY x.popularity DESC LIMIT @n)
                           ) i
                     ORDER BY i.trending DESC, i.popularity DESC
                     LIMIT @n
                 ) c
                """;
            var rows = await QueryAsync(sql, lang, cmd => TranslationService.AddParam(cmd, "n", perCategory));
            return rows.GroupBy(x => x.Kategori).ToDictionary(g => g.Key, g => g.ToList());
        });
    }

    // ------------------------------------------------------------------
    // Kullaniciya ozel oneriler
    // ------------------------------------------------------------------

    public sealed class Personal
    {
        public List<HomeCard> ForYou { get; init; } = new();
        public List<HomeRow> BecauseRows { get; init; } = new();
        public bool HasRatings { get; init; }
    }

    public async Task<Personal> GetPersonalAsync(int userId, string lang)
    {
        if (!Enabled)
        {
            return new Personal();
        }

        return await CachedAsync($"home:personal:{userId}:{lang}", TimeSpan.FromMinutes(10), async () =>
        {
            var mine = await _db.MedyaOgeleri.AsNoTracking()
                .Where(x => x.AppUserId == userId)
                .Select(x => new { x.CatalogItemId, x.Izlendi, x.DegerlendirmeSeviyesi, x.OlusturmaTarihi })
                .ToListAsync();

            var exclude = mine.Where(x => x.CatalogItemId != null).Select(x => x.CatalogItemId!.Value).Distinct().ToArray();

            // MUK = 3 puan, Cok Iyi = 2; ikisi yoksa Iyi = 1
            var favorites = mine
                .Where(x => x.Izlendi && x.CatalogItemId != null && x.DegerlendirmeSeviyesi >= 5)
                .Select(x => (Id: x.CatalogItemId!.Value, Weight: x.DegerlendirmeSeviyesi == 6 ? 3.0 : 2.0, x.OlusturmaTarihi))
                .ToList();
            if (favorites.Count < 3)
            {
                favorites.AddRange(mine
                    .Where(x => x.Izlendi && x.CatalogItemId != null && x.DegerlendirmeSeviyesi == 4)
                    .Select(x => (Id: x.CatalogItemId!.Value, Weight: 1.0, x.OlusturmaTarihi)));
            }

            if (favorites.Count == 0)
            {
                return new Personal { HasRatings = false };
            }

            var favIds = favorites.Select(f => f.Id).Distinct().ToList();
            var favItems = await _db.CatalogItems.AsNoTracking()
                .Where(x => favIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Kategori, x.Genres, x.Title, x.TitleTr })
                .ToListAsync();

            // Tur agirliklari (kategori bazinda)
            var genreWeights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var catWeights = new Dictionary<MedyaKategori, double>();
            foreach (var f in favorites)
            {
                var item = favItems.FirstOrDefault(x => x.Id == f.Id);
                if (item is null)
                {
                    continue;
                }

                catWeights[item.Kategori] = catWeights.GetValueOrDefault(item.Kategori) + f.Weight;
                foreach (var g in SplitGenres(item.Genres))
                {
                    var key = $"{(int)item.Kategori}|{g}";
                    genreWeights[key] = genreWeights.GetValueOrDefault(key) + f.Weight;
                }
            }

            var forYou = new List<HomeCard>();
            if (genreWeights.Count > 0)
            {
                var cats = catWeights.OrderByDescending(x => x.Value).Take(4).Select(x => (short)x.Key).ToArray();
                var top = genreWeights.OrderByDescending(x => x.Value).Take(24).ToList();
                var sql = $"""
                    WITH g AS (
                        SELECT split_part(t.key, '|', 1)::smallint AS k, split_part(t.key, '|', 2) AS genre, t.w
                          FROM unnest(@keys::text[], @weights::float8[]) AS t(key, w)
                    ),
                    cand AS (
                        SELECT c.*
                          FROM unnest(@cats::smallint[]) AS kk
                         CROSS JOIN LATERAL (
                            SELECT x.* FROM catalog_items x
                             WHERE x.kategori = kk AND NOT x.is_adult AND x.poster_url IS NOT NULL
                               AND x.genres IS NOT NULL AND x.id <> ALL(@exclude)
                             ORDER BY x.popularity DESC
                             LIMIT 2500
                         ) c
                    ),
                    scored AS (
                        SELECT i.*, (SELECT coalesce(sum(g.w), 0) FROM g
                                      WHERE g.k = i.kategori AND i.genres ILIKE ('%' || g.genre || '%')) AS gscore
                          FROM cand i
                    )
                    SELECT {Columns}, i.gscore
                      FROM scored i
                     WHERE i.gscore > 0
                     ORDER BY i.gscore * (1 + ln(1 + greatest(i.popularity, 0)) / 10) DESC
                     LIMIT 60
                    """;
                var rows = await QueryAsync(sql, lang, cmd =>
                {
                    TranslationService.AddParam(cmd, "keys", top.Select(x => x.Key).ToArray());
                    TranslationService.AddParam(cmd, "weights", top.Select(x => x.Value).ToArray());
                    TranslationService.AddParam(cmd, "cats", cats);
                    TranslationService.AddParam(cmd, "exclude", exclude.Length == 0 ? new long[] { 0 } : exclude);
                });

                // Kategorileri karistir ki tek tur baskin olmasin
                forYou = Interleave(rows.GroupBy(x => x.Kategori).Select(g => g.ToList()).ToList()).Take(24).ToList();
            }

            var because = new List<HomeRow>();
            return new Personal { ForYou = forYou, BecauseRows = because, HasRatings = true };
        });
    }

    // ------------------------------------------------------------------
    // Yeni cikanlar + haftanin populerleri (karisik)
    // ------------------------------------------------------------------

    /// <summary>Oyun disindaki her kategori icin: son aylarda cikanlar ile haftanin populerleri sirayla karisik.</summary>
    public async Task<Dictionary<MedyaKategori, List<HomeCard>>> GetFreshAndPopularAsync(string lang, int perCategory = 20)
    {
        return await CachedAsync($"home:mixed:{lang}:{perCategory}", TimeSpan.FromMinutes(15), async () =>
        {
            var popular = await GetWeeklyPopularAsync(lang);
            var sql = $"""
                SELECT c.*
                  FROM unnest(ARRAY[1,2,3,4,5,7,8,9]::smallint[]) AS k
                 CROSS JOIN LATERAL (
                    SELECT {Columns}
                      FROM catalog_items i
                     WHERE i.kategori = k AND NOT i.is_adult AND i.poster_url IS NOT NULL
                       AND i.release_date IS NOT NULL
                       AND i.release_date <= current_date
                       AND i.release_date >= current_date - 180
                     ORDER BY i.popularity DESC, i.release_date DESC
                     LIMIT @n
                 ) c
                """;
            var fresh = (await QueryAsync(sql, lang, cmd => TranslationService.AddParam(cmd, "n", perCategory)))
                .GroupBy(x => x.Kategori).ToDictionary(g => g.Key, g => g.ToList());

            var result = new Dictionary<MedyaKategori, List<HomeCard>>();
            foreach (var k in popular.Keys.Union(fresh.Keys))
            {
                var groups = new List<List<HomeCard>>
                {
                    fresh.GetValueOrDefault(k) ?? new List<HomeCard>(),
                    popular.GetValueOrDefault(k) ?? new List<HomeCard>()
                };
                var seen = new HashSet<long>();
                result[k] = Interleave(groups).Where(x => seen.Add(x.Id)).Take(perCategory).ToList();
            }

            return result;
        });
    }

    // ------------------------------------------------------------------
    // "MUK / Cok Iyi puanladiklarina benzer": her yenilemede rastgele kategori ve eserler
    // ------------------------------------------------------------------

    private sealed class Taste
    {
        /// <summary>(seviye, kategori) -> tur agirliklari</summary>
        public Dictionary<(int Level, MedyaKategori Kategori), Dictionary<string, double>> Genres { get; } = new();
        public long[] Exclude { get; set; } = Array.Empty<long>();
    }

    public async Task<List<HomeRow>> GetTasteRowsAsync(int userId, string lang, int perRow = 16)
    {
        var rows = new List<HomeRow>();
        if (!Enabled)
        {
            return rows;
        }

        var taste = await CachedAsync($"home:taste:{userId}", TimeSpan.FromMinutes(5), async () =>
        {
            var t = new Taste();
            var mine = await _db.MedyaOgeleri.AsNoTracking()
                .Where(x => x.AppUserId == userId && x.CatalogItemId != null)
                .Select(x => new { Id = x.CatalogItemId!.Value, x.Izlendi, x.DegerlendirmeSeviyesi })
                .ToListAsync();
            t.Exclude = mine.Select(x => x.Id).Distinct().ToArray();
            var favs = mine.Where(x => x.Izlendi && x.DegerlendirmeSeviyesi >= 5).ToList();
            var ids = favs.Select(x => x.Id).Distinct().ToList();
            var items = await _db.CatalogItems.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .Select(x => new { x.Id, x.Kategori, x.Genres })
                .ToListAsync();
            foreach (var f in favs)
            {
                var item = items.FirstOrDefault(x => x.Id == f.Id);
                if (item is null)
                {
                    continue;
                }

                foreach (var g in SplitGenres(item.Genres))
                {
                    var key = (f.DegerlendirmeSeviyesi ?? 0, item.Kategori);
                    if (!t.Genres.TryGetValue(key, out var w))
                    {
                        t.Genres[key] = w = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    }

                    w[g] = w.GetValueOrDefault(g) + 1;
                }
            }

            return t;
        });

        if (taste.Genres.Count == 0)
        {
            return rows;
        }

        // Once MUK (6) sonra Cok Iyi (5); biri yoksa digerinden iki farkli kategori
        var rnd = Random.Shared;
        var picks = new List<(int Level, MedyaKategori Kategori)>();
        foreach (var level in new[] { 6, 5 })
        {
            var options = taste.Genres.Keys.Where(k => k.Level == level && !picks.Any(p => p.Kategori == k.Kategori)).ToList();
            if (options.Count == 0)
            {
                options = taste.Genres.Keys.Where(k => k.Level == level && !picks.Contains(k)).ToList();
            }

            if (options.Count > 0)
            {
                picks.Add(options[rnd.Next(options.Count)]);
            }
        }

        if (picks.Count < 2)
        {
            var rest = taste.Genres.Keys.Where(k => !picks.Contains(k)).ToList();
            if (rest.Count > 0)
            {
                picks.Add(rest[rnd.Next(rest.Count)]);
            }
        }

        var used = new HashSet<long>();
        foreach (var pick in picks.OrderByDescending(p => p.Level))
        {
            var weights = taste.Genres[pick].OrderByDescending(x => x.Value).Take(12).ToList();
            var pool = await CachedAsync($"home:tastepool:{userId}:{pick.Level}:{(int)pick.Kategori}:{lang}", TimeSpan.FromMinutes(10), async () =>
            {
                var sql = $"""
                    WITH g AS (SELECT t.genre, t.w FROM unnest(@genres::text[], @weights::float8[]) AS t(genre, w)),
                    cand AS (
                        SELECT x.* FROM catalog_items x
                         WHERE x.kategori = @k AND NOT x.is_adult AND x.poster_url IS NOT NULL
                           AND x.genres IS NOT NULL AND x.id <> ALL(@exclude)
                         ORDER BY x.popularity DESC
                         LIMIT 3000
                    ),
                    scored AS (
                        SELECT i.*, (SELECT coalesce(sum(g.w), 0) FROM g WHERE i.genres ILIKE ('%' || g.genre || '%')) AS gscore
                          FROM cand i
                    )
                    SELECT {Columns}
                      FROM scored i
                     WHERE i.gscore > 0
                     ORDER BY i.gscore * (1 + ln(1 + greatest(i.popularity, 0)) / 10) DESC
                     LIMIT 70
                    """;
                return await QueryAsync(sql, lang, cmd =>
                {
                    TranslationService.AddParam(cmd, "genres", weights.Select(x => x.Key).ToArray());
                    TranslationService.AddParam(cmd, "weights", weights.Select(x => x.Value).ToArray());
                    TranslationService.AddParam(cmd, "k", (short)pick.Kategori);
                    TranslationService.AddParam(cmd, "exclude", taste.Exclude.Length == 0 ? new long[] { 0 } : taste.Exclude);
                });
            });

            var items = pool.OrderBy(_ => rnd.Next()).Where(x => used.Add(x.Id)).Take(perRow).ToList();
            if (items.Count >= 4)
            {
                rows.Add(new HomeRow(string.Empty, null, items, pick.Kategori, pick.Level));
            }
        }

        return rows;
    }

    public void InvalidatePersonal(int userId)
    {
        _cache.Remove($"home:taste:{userId}");
        _cache.Remove($"home:personal:{userId}:tr");
        _cache.Remove($"home:personal:{userId}:en");
    }

    // ------------------------------------------------------------------

    private static IEnumerable<string> SplitGenres(string? genres) =>
        (genres ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(g => g.Length > 1 && g.Length < 40)
            .Select(g => g.Replace("%", string.Empty).Replace("_", " "));

    private static IEnumerable<HomeCard> Interleave(List<List<HomeCard>> groups)
    {
        var max = groups.Count == 0 ? 0 : groups.Max(g => g.Count);
        for (var i = 0; i < max; i++)
        {
            foreach (var g in groups)
            {
                if (i < g.Count)
                {
                    yield return g[i];
                }
            }
        }
    }

    private async Task<T> CachedAsync<T>(string key, TimeSpan ttl, Func<Task<T>> factory) where T : new()
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null)
        {
            return hit;
        }

        if (!Enabled)
        {
            return new T();
        }

        T value;
        try
        {
            value = await factory();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Anasayfa verisi okunamadi: {Key}", key);
            return new T();
        }

        _cache.Set(key, value, ttl);
        return value;
    }

    private async Task<List<HomeCard>> QueryAsync(string sql, string lang, Action<DbCommand> bind)
    {
        var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 15;
        bind(cmd);
        var list = new List<HomeCard>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            string? S(string col)
            {
                var i = r.GetOrdinal(col);
                return r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
            }

            var titleTr = S("title_tr");
            var overviewTr = S("overview_tr");
            var scoreOrd = r.GetOrdinal("score");
            list.Add(new HomeCard(
                Convert.ToInt64(r.GetValue(r.GetOrdinal("id")), CultureInfo.InvariantCulture),
                (MedyaKategori)Convert.ToInt32(r.GetValue(r.GetOrdinal("kategori")), CultureInfo.InvariantCulture),
                lang == "tr" && !string.IsNullOrWhiteSpace(titleTr) ? titleTr! : S("title") ?? string.Empty,
                S("year"),
                S("poster_url"),
                S("backdrop_url"),
                S("genres"),
                lang == "tr" && !string.IsNullOrWhiteSpace(overviewTr) ? overviewTr : S("overview"),
                r.IsDBNull(scoreOrd) ? null : Convert.ToDouble(r.GetValue(scoreOrd), CultureInfo.InvariantCulture).ToString("0.0", CultureInfo.InvariantCulture)));
        }

        return list;
    }
}
