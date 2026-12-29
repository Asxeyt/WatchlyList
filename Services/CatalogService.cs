using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using KategoriSecici.Data;
using KategoriSecici.Models;
using KategoriSecici.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace KategoriSecici.Services;

/// <summary>
/// Watchly'nin kendi katalog veritabani + arama motoru.
///
/// Arama akisi (SearchCatalog):
///   1) Once PostgreSQL katalogunda ara (watchly_search: yazim hatasi toleransli, Turkce karakter bagimsiz,
///      alternatif isimler, populerlige gore siralama). Milyonlarca eserde ~50-250 ms.
///   2) Katalogda guclu bir eslesme yoksa (henuz ice aktarilmamis bir eser) canli API'lere sor
///      (Jikan/MAL, TVMaze, Steam, OpenLibrary...).
///   3) Canli sonuclari kataloga kaydet -> bir dahaki aramada direkt veritabanindan gelir.
///      Yani katalog hem ice aktarici ile hem de kullanicilar aradikca kendiliginden buyur.
/// </summary>
public class CatalogService
{
    private readonly AppDbContext _db;
    private readonly LiveCatalogService _live;
    private readonly IMemoryCache _cache;
    private readonly FuzzyTitleIndex _fuzzy;
    private readonly ILogger<CatalogService> _logger;
    private readonly bool _liveFallback;
    private readonly bool _saveLiveResults;

    public CatalogService(AppDbContext db, LiveCatalogService live, IMemoryCache cache, FuzzyTitleIndex fuzzy, IConfiguration configuration, ILogger<CatalogService> logger)
    {
        _fuzzy = fuzzy;
        _db = db;
        _live = live;
        _cache = cache;
        _logger = logger;
        _liveFallback = !IsFalse(configuration["Catalog:LiveFallback"] ?? Environment.GetEnvironmentVariable("CATALOG_LIVE_FALLBACK"));
        _saveLiveResults = !IsFalse(configuration["Catalog:SaveLiveResults"] ?? Environment.GetEnvironmentVariable("CATALOG_SAVE_LIVE_RESULTS"));
    }

    /// <summary>Katalog sadece PostgreSQL ile calisir (SQLite yerel deneme modunda kapali).</summary>
    public bool Enabled => _db.Database.IsNpgsql();

    // ------------------------------------------------------------------
    // ARAMA
    // ------------------------------------------------------------------

    public async Task<List<CatalogSuggestionViewModel>> SearchAsync(MedyaKategori kategori, string query, string lang, int limit = 12)
    {
        query = (query ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            return new List<CatalogSuggestionViewModel>();
        }

        if (query.Length > 200)
        {
            query = query[..200];
        }

        var dbResults = new List<CatalogSuggestionViewModel>();
        if (Enabled)
        {
            try
            {
                dbResults = await SearchDatabaseAsync(kategori, query, lang, limit);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Katalog aramasi basarisiz, canli aramaya geciliyor");
            }
        }

        var strongMatch = dbResults.Any(x => x.MatchLevel >= 3);
        var enough = dbResults.Count >= Math.Min(limit, 5);
        if (!_liveFallback && Enabled)
        {
            return dbResults;
        }

        if (strongMatch && enough)
        {
            return dbResults;
        }

        // Katalogda yeterli/guclu sonuc yok -> canli kaynaklar
        List<CatalogSuggestionViewModel> live;
        try
        {
            // Katalogda sonuc varsa canli aramayi uzun beklemeyiz (arka planda bitip onbellege yazilir)
            live = await LiveCatalogService.WithDeadline(_live.SearchByCategoryAsync(kategori, query, lang),
                TimeSpan.FromSeconds(dbResults.Count > 0 ? 2.5 : 5), new List<CatalogSuggestionViewModel>());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Canli arama basarisiz");
            live = new List<CatalogSuggestionViewModel>();
        }

        if (Enabled && _saveLiveResults && live.Count > 0)
        {
            await SaveLiveResultsAsync(kategori, live.Take(limit).ToList());
        }

        // Veritabani sonuclari once (guclu eslesme varsa), sonra canli sonuclar; ayni isim tekrar etmesin
        var merged = (strongMatch ? dbResults.Concat(live) : live.Concat(dbResults))
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => TextNormalizer.Fold(x.Name) + "|" + x.Year)
            .Select(g => g.OrderByDescending(x => x.CatalogId.HasValue).First())
            .Take(limit)
            .ToList();

        return merged;
    }

    private async Task<List<CatalogSuggestionViewModel>> SearchDatabaseAsync(MedyaKategori kategori, string query, string lang, int limit)
    {
        var conn = await OpenAsync();
        var list = new List<CatalogSuggestionViewModel>();
        if (query.Trim().Length >= 3)
        {
            list.AddRange((await SearchAllAsync(query, lang, limit, default, kategori)).Select(x => x.Eser));
        }

        // 1-2 harf ya da hizli aramada hic sonuc yok: tum katalogu tarayan asil fonksiyon
        if (list.Count == 0)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT i.id, i.title, i.original_title, i.title_tr, i.year, i.release_date, i.poster_url,
                       i.genres, i.overview, i.overview_tr, i.score, i.price, i.creators, i.cast_text, i.trailer_url,
                       s.match_level
                  FROM watchly_search(@q, @k, @n, true) s
                  JOIN catalog_items i ON i.id = s.item_id
                 ORDER BY s.rank DESC
                """;
            cmd.CommandTimeout = 10;
            TranslationService.AddParam(cmd, "q", query);
            TranslationService.AddParam(cmd, "k", (short)kategori);
            TranslationService.AddParam(cmd, "n", limit);

            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    list.Add(ReadSuggestion(reader, lang));
                }
            }
        }

        // Kitap, cizgi roman, manga, webtoon: yazar adiyla da ara
        if ((kategori is MedyaKategori.Kitap or MedyaKategori.CizgiRoman or MedyaKategori.Manga or MedyaKategori.Webtoon)
            && query.Trim().Length >= 3)
        {
            await using var byAuthor = conn.CreateCommand();
            byAuthor.CommandText = """
                SELECT i.id, i.title, i.original_title, i.title_tr, i.year, i.release_date, i.poster_url,
                       i.genres, i.overview, i.overview_tr, i.score, i.price, i.creators, i.cast_text, i.trailer_url,
                       2::smallint AS match_level
                  FROM catalog_items i
                 WHERE i.kategori = @k AND i.creators IS NOT NULL
                   AND lower(i.creators) LIKE ('%' || lower(@q) || '%')
                 ORDER BY i.popularity DESC
                 LIMIT @n
                """;
            byAuthor.CommandTimeout = 10;
            TranslationService.AddParam(byAuthor, "q", query.Trim().Replace("%", string.Empty).Replace("_", string.Empty).Replace("\\", string.Empty));
            TranslationService.AddParam(byAuthor, "k", (short)kategori);
            TranslationService.AddParam(byAuthor, "n", limit);
            await using var reader = await byAuthor.ExecuteReaderAsync();
            var seen = list.Select(x => x.CatalogId).ToHashSet();
            while (await reader.ReadAsync())
            {
                var row = ReadSuggestion(reader, lang);
                if (seen.Add(row.CatalogId))
                {
                    list.Add(row);
                }
            }
        }

        return list;
    }

    public sealed record GenelSonuc(MedyaKategori Kategori, CatalogSuggestionViewModel Eser);

    /// <summary>
    /// Hizli katalog aramasi. Kategori verilmezse tum kategoriler (anasayfa, yetiskin icerik haric).
    /// </summary>
    public async Task<List<GenelSonuc>> SearchAllAsync(string query, string lang, int limit, CancellationToken ct = default, MedyaKategori? kategori = null)
    {
        var list = new List<GenelSonuc>();
        query = (query ?? string.Empty).Trim();
        if (!Enabled || query.Length == 0)
        {
            return list;
        }

        var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        // 1-2 harf milyonlarca isimle eslesir: yalnizca her kategorinin en populer isimlerine bak
        // (ix_catalog_titles_pop ile sinirli okuma). 3+ harf: isimde gecenler; yazim hatalari asagida bellekten.
        var filter = kategori is null ? "NOT t.is_adult" : "t.kategori = @k";
        var source = query.Length < 3
            ? """
              (SELECT c.item_id, max(c.s) AS rank, max(c.lvl)::smallint AS match_level
                 FROM (SELECT p.item_id,
                              (CASE WHEN p.norm = f.q THEN 3.0 WHEN p.norm LIKE f.q || '%' THEN 2.2 ELSE 2.0 END) + ln(1 + p.popularity) * 0.12 AS s,
                              (CASE WHEN p.norm = f.q THEN 5 WHEN p.norm LIKE f.q || '%' THEN 3 ELSE 2 END) AS lvl
                         FROM (SELECT watchly_fold(@q) AS q) f
                        CROSS JOIN generate_series(1, 9) k
                        CROSS JOIN LATERAL (SELECT t.item_id, t.norm, t.popularity, t.is_adult
                                              FROM catalog_titles t WHERE t.kategori = k::smallint
                                             ORDER BY t.popularity DESC LIMIT 1500) p
                        WHERE f.q <> '' AND NOT p.is_adult
                          AND (p.norm LIKE f.q || '%' OR p.norm LIKE '% ' || f.q || '%')) c
                GROUP BY c.item_id ORDER BY 2 DESC LIMIT @n)
              """
            : $"""
              (SELECT c.item_id, max(c.s) AS rank, max(c.lvl)::smallint AS match_level
                 FROM (SELECT p.item_id,
                              (CASE WHEN p.norm = f.q THEN 4.0 WHEN p.norm LIKE f.q || ' %' THEN 3.2 WHEN p.norm LIKE f.q || '%' THEN 2.9
                                    WHEN p.norm LIKE '% ' || f.q || '%' THEN 2.5 ELSE 2.0 END)
                              + ln(1 + p.popularity) * 0.12 AS s,
                              (CASE WHEN p.norm = f.q THEN 5 WHEN p.norm LIKE f.q || '%' THEN 3 ELSE 2 END) AS lvl
                         FROM (SELECT watchly_fold(@q) AS q) f
                        CROSS JOIN LATERAL (SELECT t.item_id, t.norm, t.popularity
                                              FROM catalog_titles t
                                             WHERE {filter}
                                               AND t.norm LIKE '%' || f.q || '%'
                                             ORDER BY t.popularity DESC LIMIT 400) p
                        WHERE f.q <> '') c
                GROUP BY c.item_id ORDER BY 2 DESC LIMIT @n)
              """;
        cmd.CommandText = $"""
            SELECT i.id, i.title, i.original_title, i.title_tr, i.year, i.release_date, i.poster_url,
                   i.genres, i.overview, i.overview_tr, i.score, i.price, i.creators, i.cast_text, i.trailer_url,
                   s.match_level, i.kategori
              FROM {source} s
              JOIN catalog_items i ON i.id = s.item_id
             ORDER BY s.rank DESC
            """;
        cmd.CommandTimeout = 10;
        TranslationService.AddParam(cmd, "q", query.Length > 200 ? query[..200] : query);
        TranslationService.AddParam(cmd, "n", limit);
        if (kategori is not null)
        {
            TranslationService.AddParam(cmd, "k", (short)kategori.Value);
        }

        await ReadAllAsync(cmd);

        // Yeterli sonuc yoksa yazim hatasini hesaba katarak benzer isimleri ekle
        if (query.Length >= 3 && list.Count < limit)
        {
            var have = list.Select(x => x.Eser.CatalogId ?? 0).ToHashSet();
            var ids = _fuzzy.Search(TextNormalizer.Fold(query), limit - list.Count, have, kategori);
            if (ids.Count > 0)
            {
                await using var more = conn.CreateCommand();
                more.CommandText = """
                    SELECT i.id, i.title, i.original_title, i.title_tr, i.year, i.release_date, i.poster_url,
                           i.genres, i.overview, i.overview_tr, i.score, i.price, i.creators, i.cast_text, i.trailer_url,
                           0::smallint AS match_level, i.kategori
                      FROM unnest(@ids::bigint[]) WITH ORDINALITY AS s(id, ord)
                      JOIN catalog_items i ON i.id = s.id
                     ORDER BY s.ord
                    """;
                more.CommandTimeout = 10;
                TranslationService.AddParam(more, "ids", ids.ToArray());
                await ReadAllAsync(more);
            }
        }

        return list;

        async Task ReadAllAsync(DbCommand command)
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var k = (MedyaKategori)Convert.ToInt32(reader.GetValue(reader.GetOrdinal("kategori")), CultureInfo.InvariantCulture);
                list.Add(new GenelSonuc(k, ReadSuggestion(reader, lang)));
            }
        }
    }

    private static CatalogSuggestionViewModel ReadSuggestion(DbDataReader r, string lang)
    {
        string? S(string col)
        {
            var i = r.GetOrdinal(col);
            return r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
        }

        var title = S("title") ?? string.Empty;
        var titleTr = S("title_tr");
        var original = S("original_title");
        var name = lang == "tr" && !string.IsNullOrWhiteSpace(titleTr) ? titleTr! : title;
        var alt = !string.Equals(name, title, StringComparison.Ordinal) ? title
            : (!string.IsNullOrWhiteSpace(original) && !string.Equals(original, title, StringComparison.Ordinal) ? original! : string.Empty);
        var overview = lang == "tr" && !string.IsNullOrWhiteSpace(S("overview_tr")) ? S("overview_tr") : S("overview");

        var scoreOrdinal = r.GetOrdinal("score");
        var score = r.IsDBNull(scoreOrdinal) ? string.Empty : Convert.ToDouble(r.GetValue(scoreOrdinal), CultureInfo.InvariantCulture).ToString("0.0", CultureInfo.InvariantCulture);
        var year = S("year") ?? string.Empty;
        var releaseOrdinal = r.GetOrdinal("release_date");
        var release = r.IsDBNull(releaseOrdinal) ? year : FormatDate(r.GetValue(releaseOrdinal));
        var matchOrdinal = r.GetOrdinal("match_level");

        return new CatalogSuggestionViewModel
        {
            CatalogId = Convert.ToInt64(r.GetValue(r.GetOrdinal("id")), CultureInfo.InvariantCulture),
            Name = name,
            AltName = alt,
            Genre = S("genres") ?? string.Empty,
            PosterUrl = S("poster_url") ?? string.Empty,
            Summary = Shorten(overview, 600),
            Score = score,
            Price = S("price") ?? string.Empty,
            ReleaseDate = release,
            Year = year,
            Creator = S("creators") ?? string.Empty,
            Cast = S("cast_text") ?? string.Empty,
            TrailerUrl = S("trailer_url") ?? string.Empty,
            MatchLevel = r.IsDBNull(matchOrdinal) ? 0 : Convert.ToInt32(r.GetValue(matchOrdinal), CultureInfo.InvariantCulture)
        };
    }

    private static string FormatDate(object value) => value switch
    {
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static string Shorten(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var t = text.Trim();
        return t.Length <= max ? t : t[..max].TrimEnd() + "...";
    }

    // ------------------------------------------------------------------
    // KAYIT / OKUMA
    // ------------------------------------------------------------------

    public async Task<CatalogItem?> GetAsync(long id)
    {
        if (!Enabled)
        {
            return null;
        }

        return await _db.CatalogItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
    }

    /// <summary>Canli aramadan gelen sonuclari kataloga yazar (kaynak kimligi olanlari).</summary>
    public async Task SaveLiveResultsAsync(MedyaKategori kategori, List<CatalogSuggestionViewModel> items)
    {
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Source) || string.IsNullOrWhiteSpace(item.SourceId) || string.IsNullOrWhiteSpace(item.Name))
            {
                continue;
            }

            try
            {
                item.CatalogId = await UpsertAsync(kategori, item);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Canli sonuc kataloga yazilamadi: {Name}", item.Name);
            }
        }
    }

    /// <summary>watchly_upsert_item SQL fonksiyonunu cagirir; katalog kaydinin id'sini dondurur.</summary>
    public async Task<long?> UpsertAsync(MedyaKategori kategori, CatalogSuggestionViewModel item)
    {
        if (!Enabled)
        {
            return null;
        }

        var payload = new Dictionary<string, object?>
        {
            ["kategori"] = (int)kategori,
            ["source"] = item.Source,
            ["source_id"] = item.SourceId,
            ["title"] = item.Name,
            ["poster_url"] = NullIfEmpty(item.PosterUrl),
            ["genres"] = NullIfEmpty(item.Genre),
            ["overview"] = NullIfEmpty(item.Summary),
            ["price"] = NullIfEmpty(item.Price),
            ["creators"] = NullIfEmpty(item.Creator),
            ["cast_text"] = NullIfEmpty(item.Cast),
            ["trailer_url"] = NullIfEmpty(item.TrailerUrl),
            ["external_ids"] = item.ExternalIds
        };

        if (int.TryParse(item.Year, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) && year is > 1000 and < 3000)
        {
            payload["year"] = year;
        }

        if (DateOnly.TryParseExact(item.ReleaseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var release))
        {
            payload["release_date"] = release.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            payload.TryAdd("year", release.Year);
        }

        if (double.TryParse(item.Score, NumberStyles.Float, CultureInfo.InvariantCulture, out var score) && score is > 0 and <= 10)
        {
            payload["score"] = score;
        }

        if (!string.IsNullOrWhiteSpace(item.AltName) &&
            !string.Equals(item.AltName, item.Name, StringComparison.OrdinalIgnoreCase) &&
            item.AltName.Any(char.IsLetter) &&
            !string.Equals(item.AltName, item.Genre, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(item.AltName, item.Price, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(item.AltName, item.Creator, StringComparison.OrdinalIgnoreCase))
        {
            payload["alt_titles"] = new[] { new { title = item.AltName, lang = "alt" } };
        }

        var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT watchly_upsert_item(CAST(@p AS jsonb))";
        TranslationService.AddParam(cmd, "p", JsonSerializer.Serialize(payload));
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------------
    // ANASAYFA: haftanin populerleri
    // ------------------------------------------------------------------

    public async Task<Dictionary<MedyaKategori, List<CatalogSuggestionViewModel>>> GetPopularAsync(string lang, int perCategory = 12)
    {
        var result = new Dictionary<MedyaKategori, List<CatalogSuggestionViewModel>>();
        if (!Enabled)
        {
            return result;
        }

        var cacheKey = $"popular:{lang}:{perCategory}";
        if (_cache.TryGetValue(cacheKey, out Dictionary<MedyaKategori, List<CatalogSuggestionViewModel>>? cached) && cached is not null)
        {
            return cached;
        }

        try
        {
            var conn = await OpenAsync();
            await using var cmd = conn.CreateCommand();
            // Her kategoride once "trending" (haftalik), yoksa genel populerlik
            cmd.CommandText = """
                SELECT c.*
                  FROM generate_series(1, 9) AS k
                 CROSS JOIN LATERAL (
                    SELECT u.id, u.kategori, u.title, u.original_title, u.title_tr, u.year, u.release_date, u.poster_url,
                           u.genres, u.overview, u.overview_tr, u.score, u.price, u.creators, u.cast_text, u.trailer_url,
                           0::smallint AS match_level
                      FROM (
                            (SELECT i.* FROM catalog_items i
                              WHERE i.kategori = k AND NOT i.is_adult AND i.trending > 0 AND i.poster_url IS NOT NULL
                              ORDER BY i.trending DESC LIMIT @n)
                            UNION
                            (SELECT i.* FROM catalog_items i
                              WHERE i.kategori = k AND NOT i.is_adult AND i.poster_url IS NOT NULL
                              ORDER BY i.popularity DESC LIMIT @n)
                           ) u
                     ORDER BY u.trending DESC, u.popularity DESC
                     LIMIT @n
                 ) c
                """;
            cmd.CommandTimeout = 15;
            TranslationService.AddParam(cmd, "n", perCategory);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var kategori = (MedyaKategori)Convert.ToInt32(reader.GetValue(reader.GetOrdinal("kategori")), CultureInfo.InvariantCulture);
                if (!result.TryGetValue(kategori, out var list))
                {
                    list = new List<CatalogSuggestionViewModel>();
                    result[kategori] = list;
                }

                list.Add(ReadSuggestion(reader, lang));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Populer listesi okunamadi");
        }

        _cache.Set(cacheKey, result, TimeSpan.FromMinutes(15));
        return result;
    }

    /// <summary>Ayni kategoride, turu benzeyen populer eserler (detay sayfasi "benzer icerikler").</summary>
    public async Task<List<CatalogSuggestionViewModel>> GetSimilarAsync(CatalogItem item, string lang, int limit = 8)
    {
        var result = new List<CatalogSuggestionViewModel>();
        if (!Enabled || string.IsNullOrWhiteSpace(item.Genres))
        {
            return result;
        }

        var genres = item.Genres.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(g => g.Length > 1)
            .Take(3)
            .ToArray();
        if (genres.Length == 0)
        {
            return result;
        }

        try
        {
            var conn = await OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT i.id, i.title, i.original_title, i.title_tr, i.year, i.release_date, i.poster_url,
                       i.genres, i.overview, i.overview_tr, i.score, i.price, i.creators, i.cast_text, i.trailer_url,
                       0::smallint AS match_level
                  FROM catalog_items i
                 WHERE i.kategori = @k AND i.id <> @id AND NOT i.is_adult AND i.poster_url IS NOT NULL
                   AND i.genres ILIKE ('%' || @g1 || '%')
                 ORDER BY (CASE WHEN @g2 <> '' AND i.genres ILIKE ('%' || @g2 || '%') THEN 1 ELSE 0 END) DESC,
                          i.popularity DESC
                 LIMIT @n
                """;
            cmd.CommandTimeout = 10;
            TranslationService.AddParam(cmd, "k", (short)item.Kategori);
            TranslationService.AddParam(cmd, "id", item.Id);
            TranslationService.AddParam(cmd, "g1", genres[0]);
            TranslationService.AddParam(cmd, "g2", genres.Length > 1 ? genres[1] : string.Empty);
            TranslationService.AddParam(cmd, "n", limit);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                result.Add(ReadSuggestion(reader, lang));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Benzer icerikler okunamadi");
        }

        return result;
    }

    // ------------------------------------------------------------------

    private async Task<DbConnection> OpenAsync()
    {
        var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        return conn;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsFalse(string? value) =>
        string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) || value == "0";
}
