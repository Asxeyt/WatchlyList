using System.Data.Common;
using KategoriSecici.Data;
using KategoriSecici.Models;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Services;

/// <summary>
/// Yazim hatasi toleransli arama icin bellekteki isim dizini ("intersteller" -> "Interstellar").
/// Her kategorinin en populer isimlerini 3'lu harf gruplarina (trigram) bolunmus tutar; arama ~10-30 ms.
/// Ayni is veritabaninda 2,5 milyon isim uzerinde saniyeler suruyordu.
/// Acilista arka planda yuklenir, 12 saatte bir yenilenir; hazir degilse arama yalnizca tam eslesme dondurur.
/// </summary>
public sealed class FuzzyTitleIndex : BackgroundService
{
    private const int PerCategory = 15000;
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(12);

    private sealed record Snapshot(long[] Ids, byte[] Kategori, float[] Popularity, int[] Start, int[] Grams);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<FuzzyTitleIndex> _logger;
    private volatile Snapshot? _data;

    public FuzzyTitleIndex(IServiceScopeFactory scopes, ILogger<FuzzyTitleIndex> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = RefreshEvery;
            try
            {
                await LoadAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Yazim hatasi dizini yuklenemedi, birazdan tekrar denenecek");
                wait = TimeSpan.FromMinutes(1);
            }

            try { await Task.Delay(wait, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!db.Database.IsNpgsql())
        {
            return;
        }

        await db.Database.OpenConnectionAsync(ct);
        var ids = new List<long>();
        var cats = new List<byte>();
        var pops = new List<float>();
        var start = new List<int> { 0 };
        var grams = new List<int>();
        foreach (var k in Enum.GetValues<MedyaKategori>())
        {
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = """
                SELECT x.item_id, x.norm, x.popularity
                  FROM (SELECT t.item_id, t.norm, t.popularity, t.is_adult
                          FROM catalog_titles t WHERE t.kategori = @k
                         ORDER BY t.popularity DESC LIMIT @n) x
                 WHERE NOT x.is_adult
                """;
            cmd.CommandTimeout = 120;
            TranslationService.AddParam(cmd, "k", (short)k);
            TranslationService.AddParam(cmd, "n", PerCategory);
            await using DbDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var g = Trigrams(r.GetString(1));
                if (g.Length == 0)
                {
                    continue;
                }

                ids.Add(r.GetInt64(0));
                cats.Add((byte)k);
                pops.Add((float)Math.Log(1 + Math.Max(0, Convert.ToDouble(r.GetValue(2)))));
                grams.AddRange(g);
                start.Add(grams.Count);
            }
        }

        _data = new Snapshot(ids.ToArray(), cats.ToArray(), pops.ToArray(), start.ToArray(), grams.ToArray());
        _logger.LogInformation("Yazim hatasi dizini hazir: {Count} isim", ids.Count);
    }

    /// <param name="foldedQuery">TextNormalizer.Fold ile sadelestirilmis sorgu.</param>
    public List<long> Search(string foldedQuery, int limit, ICollection<long> exclude, MedyaKategori? kategori = null)
    {
        var d = _data;
        var q = Trigrams(foldedQuery);
        if (d is null || q.Length < 3 || limit <= 0)
        {
            return new List<long>();
        }

        var best = new Dictionary<long, double>();
        for (var i = 0; i < d.Ids.Length; i++)
        {
            if (kategori is not null && d.Kategori[i] != (byte)kategori.Value)
            {
                continue;
            }

            var (a, b, end, common) = (0, d.Start[i], d.Start[i + 1], 0);
            var size = end - b;
            while (a < q.Length && b < end)
            {
                var diff = q[a].CompareTo(d.Grams[b]);
                if (diff == 0) { common++; a++; b++; }
                else if (diff < 0) { a++; }
                else { b++; }
            }

            var contained = (double)common / q.Length;                    // sorgunun ne kadari isimde var
            var similarity = (double)common / (q.Length + size - common); // iki ismin genel benzerligi
            if (contained < 0.6 && similarity < 0.35)
            {
                continue;
            }

            var score = contained + similarity + d.Popularity[i] * 0.06;
            if (!best.TryGetValue(d.Ids[i], out var old) || score > old)
            {
                best[d.Ids[i]] = score;
            }
        }

        return best.Where(x => !exclude.Contains(x.Key)).OrderByDescending(x => x.Value).Take(limit).Select(x => x.Key).ToList();
    }

    /// <summary>pg_trgm gibi: her kelime "  kelime " diye doldurulup 3'lu gruplara bolunur (sirali, tekrarsiz).</summary>
    private static int[] Trigrams(string text)
    {
        var set = new HashSet<int>();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var w = "  " + word + " ";
            for (var i = 0; i + 3 <= w.Length; i++)
            {
                set.Add(((w[i] & 0x3FF) << 20) | ((w[i + 1] & 0x3FF) << 10) | (w[i + 2] & 0x3FF));
            }
        }

        var result = set.ToArray();
        Array.Sort(result);
        return result;
    }
}
