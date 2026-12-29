using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KategoriSecici.Data;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Services;

/// <summary>
/// Tur/konu metinlerini TR &lt;-&gt; EN cevirir.
/// Eski surumde her sayfa acilisinda her oge icin ayri ayri dis servise gidiliyordu
/// (listede 50 oge = 100 HTTP istegi). Artik:
///   1) bellek onbellegi, 2) PostgreSQL'de kalici onbellek (translation_cache),
///   3) istek basina en fazla <see cref="MaxRemoteCallsPerRequest"/> yeni ceviri.
/// Siniri asan metinler o istekte cevrilmeden gosterilir, sonraki acilista cevrilir.
/// </summary>
public class TranslationService
{
    private static readonly ConcurrentDictionary<string, string> MemoryCache = new(StringComparer.Ordinal);
    private const int MaxMemoryEntries = 50_000;
    private const int MaxRemoteCallsPerRequest = 12;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppDbContext _db;
    private readonly ILogger<TranslationService> _logger;
    private readonly bool _enabled;
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private int _remoteCalls;

    public TranslationService(IHttpClientFactory httpClientFactory, AppDbContext db, IConfiguration configuration, ILogger<TranslationService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _db = db;
        _logger = logger;
        _enabled = !string.Equals(configuration["Translation:Enabled"] ?? Environment.GetEnvironmentVariable("TRANSLATION_ENABLED"), "false", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> TranslateIfNeededAsync(string? text, string targetLang)
    {
        var value = (text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var lang = LiveCatalogService.NormalizeLang(targetLang);
        var hasTurkishChars = value.IndexOfAny(new[] { 'ç', 'ğ', 'ı', 'ö', 'ş', 'ü', 'Ç', 'Ğ', 'İ', 'Ö', 'Ş', 'Ü' }) >= 0;

        if (lang == "tr" && hasTurkishChars)
        {
            return value;
        }

        if (lang == "en" && !hasTurkishChars)
        {
            return value;
        }

        // Sadece sayi/puan gibi metinleri cevirmeye gerek yok
        if (!value.Any(char.IsLetter))
        {
            return value;
        }

        if (!_enabled)
        {
            return value;
        }

        var hash = Hash(value);
        var cacheKey = $"{lang}|{hash}";
        if (MemoryCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var fromDb = await ReadDbCacheAsync(lang, hash);
        if (fromDb is not null)
        {
            Remember(cacheKey, fromDb);
            return fromDb;
        }

        if (Interlocked.Increment(ref _remoteCalls) > MaxRemoteCallsPerRequest)
        {
            return value;
        }

        var translated = await TranslateRemoteAsync(value, lang);
        if (translated is null)
        {
            return value;
        }

        Remember(cacheKey, translated);
        await WriteDbCacheAsync(lang, hash, translated);
        return translated;
    }

    private async Task<string?> TranslateRemoteAsync(string value, string lang)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("translate");
            // Cok uzun metinler URL sinirini asmasin
            var text = value.Length > 1800 ? value[..1800] : value;
            var url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl={lang}&dt=t&q={Uri.EscapeDataString(text)}";
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            var sb = new StringBuilder();
            var chunks = doc.RootElement[0];
            if (chunks.ValueKind == JsonValueKind.Array)
            {
                foreach (var ch in chunks.EnumerateArray())
                {
                    if (ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0 && ch[0].ValueKind == JsonValueKind.String)
                    {
                        sb.Append(ch[0].GetString());
                    }
                }
            }

            var translated = sb.ToString().Trim();
            return string.IsNullOrWhiteSpace(translated) ? null : translated;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ceviri basarisiz");
            return null;
        }
    }

    private static void Remember(string key, string value)
    {
        if (MemoryCache.Count > MaxMemoryEntries)
        {
            MemoryCache.Clear();
        }

        MemoryCache[key] = value;
    }

    private static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes);
    }

    private bool UsePostgres => _db.Database.IsNpgsql();

    private async Task<string?> ReadDbCacheAsync(string lang, string hash)
    {
        if (!UsePostgres)
        {
            return null;
        }

        await _dbLock.WaitAsync();
        try
        {
            var conn = await OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT translated FROM translation_cache WHERE lang = @lang AND source_hash = @hash";
            AddParam(cmd, "lang", lang);
            AddParam(cmd, "hash", hash);
            var result = await cmd.ExecuteScalarAsync();
            return result as string;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ceviri onbellegi okunamadi");
            return null;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private async Task WriteDbCacheAsync(string lang, string hash, string translated)
    {
        if (!UsePostgres)
        {
            return;
        }

        await _dbLock.WaitAsync();
        try
        {
            var conn = await OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO translation_cache (lang, source_hash, translated) VALUES (@lang, @hash, @text) ON CONFLICT DO NOTHING";
            AddParam(cmd, "lang", lang);
            AddParam(cmd, "hash", hash);
            AddParam(cmd, "text", translated);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ceviri onbellegi yazilamadi");
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private async Task<DbConnection> OpenAsync()
    {
        var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync();
        }

        return conn;
    }

    internal static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
