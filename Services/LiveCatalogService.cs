using Microsoft.Extensions.Caching.Memory;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KategoriSecici.Models;
using KategoriSecici.ViewModels;

namespace KategoriSecici.Services;

/// <summary>
/// Canli (anlik) dis kaynak aramalari: Jikan/MAL, TVMaze, Steam, OpenLibrary, Google Books,
/// AniList, MangaDex, Kitsu, YTS, OMDb, iTunes, IMDb onerileri.
/// Eskiden HomeController icindeydi (3300+ satir); buraya tasindi.
/// Katalog veritabaninda bulunamayan eserler icin yedek olarak kullanilir.
/// </summary>
public class LiveCatalogService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TranslationService _translator;

    private readonly string _googleBooksKey;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
    private readonly IServiceScopeFactory _scopes;

    public LiveCatalogService(IHttpClientFactory httpClientFactory, TranslationService translator, IConfiguration configuration, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, IServiceScopeFactory scopes)
    {
        _cache = cache;
        _scopes = scopes;
        _httpClientFactory = httpClientFactory;
        _translator = translator;
        _googleBooksKey = (configuration["GOOGLE_BOOKS_API_KEY"] ?? configuration["GoogleBooks:ApiKey"] ?? string.Empty).Trim();
    }

    /// <summary>Anahtarsiz Google Books kotasi tum dunyayla ortak; anahtar varsa ekle.</summary>
    private string GoogleKeyParam => _googleBooksKey.Length == 0 ? string.Empty : "&key=" + Uri.EscapeDataString(_googleBooksKey);

    internal static string NormalizeLang(string? lang)
    {
        return string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
    }

    internal static string BuildSimilarQuery(string name)
    {
        var words = (name ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return name ?? string.Empty;
        }

        if (words.Length == 1)
        {
            return words[0];
        }

        return string.Join(' ', words.Take(2));
    }

    private async Task<List<CatalogSuggestionViewModel>> BuildSimilarSuggestionsCoreAsync(MedyaKategori kategori, string name, string? genre, string lang)
    {
        if (kategori == MedyaKategori.Anime)
        {
            var anime = await BuildAnimeSimilarSuggestionsAsync(name, lang);
            var animeFiltered = anime
                .Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (animeFiltered.Count > 0)
            {
                return animeFiltered;
            }
        }

        var genreToken = (genre ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(genreToken))
        {
            var byGenre = await SearchByCategoryAsync(kategori, genreToken, lang);
            var byGenreFiltered = byGenre
                .Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (byGenreFiltered.Count > 0)
            {
                return byGenreFiltered;
            }
        }

        var byName = await SearchByCategoryAsync(kategori, BuildSimilarQuery(name), lang);
        var byNameFiltered = byName
            .Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byNameFiltered.Count > 0)
        {
            return byNameFiltered;
        }

        var tokens = name
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        foreach (var token in tokens)
        {
            var byToken = await SearchByCategoryAsync(kategori, token, lang);
            var byTokenFiltered = byToken
                .Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (byTokenFiltered.Count > 0)
            {
                return byTokenFiltered;
            }
        }

        var fallbackQuery = kategori switch
        {
            MedyaKategori.Film => "movie",
            MedyaKategori.Dizi => "series",
            MedyaKategori.Oyun => "action",
            MedyaKategori.Manga => "manga",
            MedyaKategori.Kitap => "book",
            MedyaKategori.CizgiFilm => "animation",
            MedyaKategori.CizgiRoman => "comic",
            MedyaKategori.Webtoon => "webtoon",
            _ => "top"
        };
        var byFallback = await SearchByCategoryAsync(kategori, fallbackQuery, lang);
        var byFallbackFiltered = byFallback
            .Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byFallbackFiltered.Count > 0)
        {
            return byFallbackFiltered;
        }

        var universalFallback = kategori == MedyaKategori.Oyun ? "top seller" : "top rated";
        var byUniversal = await SearchByCategoryAsync(kategori, universalFallback, lang);
        return byUniversal
            .Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    internal async Task<List<CatalogSuggestionViewModel>> BuildAnimeSimilarSuggestionsAsync(string name, string lang)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        try
        {
            var searchUrl = $"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(name)}&limit=1&sfw=true";
            await using var searchStream = await client.GetStreamAsync(searchUrl);
            using var searchDoc = await JsonDocument.ParseAsync(searchStream);
            if (!searchDoc.RootElement.TryGetProperty("data", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var first = items[0];
            if (!first.TryGetProperty("mal_id", out var malIdEl) || malIdEl.ValueKind != JsonValueKind.Number)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var malId = malIdEl.GetInt32();
            var recUrl = $"https://api.jikan.moe/v4/anime/{malId}/recommendations";
            await using var recStream = await client.GetStreamAsync(recUrl);
            using var recDoc = await JsonDocument.ParseAsync(recStream);
            if (!recDoc.RootElement.TryGetProperty("data", out var recItems) || recItems.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var rec in recItems.EnumerateArray().Take(18))
            {
                if (!rec.TryGetProperty("entry", out var entry))
                {
                    continue;
                }

                var title = entry.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var poster = string.Empty;
                if (entry.TryGetProperty("images", out var imgs) &&
                    imgs.TryGetProperty("jpg", out var jpg) &&
                    jpg.TryGetProperty("image_url", out var iu))
                {
                    poster = iu.GetString() ?? string.Empty;
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    Genre = string.Empty,
                    Summary = string.Empty,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty
                });
            }

            if (list.Count > 0)
            {
                return await LocalizeCatalogItemsAsync(list, lang);
            }

            return new List<CatalogSuggestionViewModel>();
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    private async Task<DetailExtras> FetchDetailExtrasCoreAsync(MedyaKategori kategori, string name, string lang)
    {
        return kategori switch
        {
            MedyaKategori.Film => await FetchMovieExtrasAsync(name),
            MedyaKategori.Dizi => await FetchTvExtrasAsync(name, lang),
            MedyaKategori.CizgiFilm => await FetchTvExtrasAsync(name, lang),
            MedyaKategori.Oyun => await FetchGameExtrasAsync(name, lang),
            MedyaKategori.Anime => await FetchAnimeExtrasAsync(name),
            MedyaKategori.Manga => await FetchMangaExtrasAsync(name),
            MedyaKategori.Kitap => await FetchBookExtrasAsync(name),
            MedyaKategori.CizgiRoman => await FetchBookExtrasAsync(name),
            MedyaKategori.Webtoon => await FetchBookExtrasAsync(name),
            _ => new DetailExtras()
        };
    }

    internal async Task<DetailExtras> FetchMangaExtrasAsync(string name)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var searchUrl = $"https://api.jikan.moe/v4/manga?q={Uri.EscapeDataString(name)}&limit=1&sfw=true";
        try
        {
            await using var stream = await client.GetStreamAsync(searchUrl);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
            {
                return new DetailExtras();
            }

            var first = items[0];
            if (!first.TryGetProperty("mal_id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
            {
                return new DetailExtras();
            }

            var malId = idEl.GetInt32();
            var fullUrl = $"https://api.jikan.moe/v4/manga/{malId}/full";
            await using var fstream = await client.GetStreamAsync(fullUrl);
            using var fdoc = await JsonDocument.ParseAsync(fstream);
            if (!fdoc.RootElement.TryGetProperty("data", out var data))
            {
                return new DetailExtras();
            }

            var creator = data.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array
                ? string.Join(", ", authors.EnumerateArray().Take(3).Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                : string.Empty;

            var genre = data.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array
                ? string.Join(", ", gs.EnumerateArray().Take(4).Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                : string.Empty;

            var release = data.TryGetProperty("published", out var pub) && pub.TryGetProperty("from", out var from)
                ? (from.GetString() ?? string.Empty)
                : string.Empty;

            var summary = data.TryGetProperty("synopsis", out var syn) ? (syn.GetString() ?? string.Empty) : string.Empty;
            var image = data.TryGetProperty("images", out var images) &&
                        images.TryGetProperty("jpg", out var jpg) &&
                        jpg.TryGetProperty("large_image_url", out var img)
                ? (img.GetString() ?? string.Empty)
                : string.Empty;

            return new DetailExtras
            {
                Summary = summary,
                Genre = genre,
                ReleaseDate = release,
                Creator = creator,
                Images = string.IsNullOrWhiteSpace(image) ? new List<string>() : new List<string> { NormalizePosterUrl(image) ?? image }
            };
        }
        catch
        {
            return new DetailExtras();
        }
    }

    internal async Task<DetailExtras> FetchMovieExtrasAsync(string name)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://yts.mx/api/v2/list_movies.json?query_term={Uri.EscapeDataString(name)}&limit=1";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("movies", out var movies) ||
                movies.ValueKind != JsonValueKind.Array ||
                movies.GetArrayLength() == 0)
            {
                return new DetailExtras();
            }

            var movie = movies[0];
            if (!movie.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
            {
                return new DetailExtras();
            }

            var movieId = idEl.GetInt32();
            var detailsUrl = $"https://yts.mx/api/v2/movie_details.json?movie_id={movieId}&with_images=true&with_cast=true";
            await using var detailStream = await client.GetStreamAsync(detailsUrl);
            using var detailDoc = await JsonDocument.ParseAsync(detailStream);
            if (!detailDoc.RootElement.TryGetProperty("data", out var d2) ||
                !d2.TryGetProperty("movie", out var m))
            {
                return new DetailExtras();
            }

            var extras = new DetailExtras
            {
                Summary = m.TryGetProperty("description_full", out var ds) ? (ds.GetString() ?? string.Empty) : string.Empty,
                ReleaseDate = m.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32().ToString() : string.Empty,
                Creator = "YTS",
                Genre = m.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", gs.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Take(3))
                    : string.Empty
            };

            if (m.TryGetProperty("yt_trailer_code", out var yt))
            {
                var code = yt.GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(code))
                {
                    extras.TrailerUrl = $"https://www.youtube.com/watch?v={code}";
                }
            }

            foreach (var key in new[] { "medium_screenshot_image1", "medium_screenshot_image2", "medium_screenshot_image3" })
            {
                if (m.TryGetProperty(key, out var img))
                {
                    var u = NormalizePosterUrl(img.GetString());
                    if (!string.IsNullOrWhiteSpace(u))
                    {
                        extras.Images.Add(u);
                    }
                }
            }

            if (m.TryGetProperty("cast", out var cast) && cast.ValueKind == JsonValueKind.Array)
            {
                var cards = new List<MedyaKisiKartViewModel>();
                foreach (var c in cast.EnumerateArray().Take(10))
                {
                    var actor = c.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
                    if (string.IsNullOrWhiteSpace(actor))
                    {
                        continue;
                    }

                    var role = c.TryGetProperty("character_name", out var ch) ? (ch.GetString() ?? string.Empty) : string.Empty;
                    var photo = c.TryGetProperty("url_small_image", out var pi) ? (pi.GetString() ?? string.Empty) : string.Empty;
                    cards.Add(new MedyaKisiKartViewModel
                    {
                        Ad = actor,
                        Rol = role,
                        FotografUrl = NormalizePosterUrl(photo) ?? string.Empty
                    });
                }

                extras.CastCards = cards;
                extras.Cast = string.Join(", ", cards.Select(x => x.Ad).Take(8));
            }

            return extras;
        }
        catch
        {
            return new DetailExtras();
        }
    }

    internal async Task<DetailExtras> FetchTvExtrasAsync(string name, string lang)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://api.tvmaze.com/singlesearch/shows?q={Uri.EscapeDataString(name)}&embed=cast";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new DetailExtras();
            }

            var root = doc.RootElement;
            var extras = new DetailExtras
            {
                Summary = root.TryGetProperty("summary", out var sm) ? StripHtml(sm.GetString() ?? string.Empty) : string.Empty,
                ReleaseDate = root.TryGetProperty("premiered", out var pr) ? (pr.GetString() ?? string.Empty) : string.Empty,
                Creator = root.TryGetProperty("network", out var net) && net.TryGetProperty("name", out var nn)
                    ? (nn.GetString() ?? string.Empty)
                    : string.Empty,
                Genre = root.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", gs.EnumerateArray().Take(3).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
                    : string.Empty
            };

            if (root.TryGetProperty("image", out var image) && image.TryGetProperty("original", out var org))
            {
                var main = NormalizePosterUrl(org.GetString());
                if (!string.IsNullOrWhiteSpace(main))
                {
                    extras.Images.Add(main);
                }
            }

            if (root.TryGetProperty("_embedded", out var emb) &&
                emb.TryGetProperty("cast", out var cast) &&
                cast.ValueKind == JsonValueKind.Array)
            {
                var cards = new List<MedyaKisiKartViewModel>();
                foreach (var c in cast.EnumerateArray().Take(12))
                {
                    var personName = c.TryGetProperty("person", out var p) && p.TryGetProperty("name", out var pn)
                        ? (pn.GetString() ?? string.Empty)
                        : string.Empty;
                    if (string.IsNullOrWhiteSpace(personName))
                    {
                        continue;
                    }

                    var characterName = c.TryGetProperty("character", out var ch) && ch.TryGetProperty("name", out var cn)
                        ? (cn.GetString() ?? string.Empty)
                        : string.Empty;
                    var photo = c.TryGetProperty("person", out var pp) &&
                                pp.TryGetProperty("image", out var pimg) &&
                                pimg.TryGetProperty("medium", out var pm)
                        ? (pm.GetString() ?? string.Empty)
                        : string.Empty;

                    cards.Add(new MedyaKisiKartViewModel
                    {
                        Ad = personName,
                        Rol = characterName,
                        FotografUrl = NormalizePosterUrl(photo) ?? string.Empty
                    });
                }

                extras.CastCards = cards;
                extras.Cast = string.Join(", ", cards.Select(x => x.Ad).Take(8));
            }

            extras.TrailerUrl = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(name + " trailer")}";
            return extras;
        }
        catch
        {
            return new DetailExtras();
        }
    }

    internal async Task<DetailExtras> FetchGameExtrasAsync(string name, string lang)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var apps = await SearchSteamCommunityAppsAsync(name, lang);
        var first = apps.FirstOrDefault();
        if (first is null)
        {
            return new DetailExtras();
        }

        var appUrl = $"https://steamcommunity.com/actions/SearchApps/{Uri.EscapeDataString(first.Name)}";
        try
        {
            await using var stream = await client.GetStreamAsync(appUrl);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return new DetailExtras();
            }

            var top = doc.RootElement[0];
            if (!top.TryGetProperty("appid", out var appIdEl) || appIdEl.ValueKind != JsonValueKind.Number)
            {
                return new DetailExtras();
            }

            var appId = appIdEl.GetInt32();
            var en = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
            var storeLang = en ? "english" : "turkish";
            var cc = en ? "us" : "tr";
            var detailUrl = $"https://store.steampowered.com/api/appdetails?appids={appId}&l={storeLang}&cc={cc}";
            await using var dstream = await client.GetStreamAsync(detailUrl);
            using var ddoc = await JsonDocument.ParseAsync(dstream);
            if (!ddoc.RootElement.TryGetProperty(appId.ToString(), out var appNode) ||
                !appNode.TryGetProperty("success", out var success) ||
                success.ValueKind != JsonValueKind.True ||
                !appNode.TryGetProperty("data", out var data))
            {
                return new DetailExtras();
            }

            var extras = new DetailExtras
            {
                Summary = data.TryGetProperty("detailed_description", out var dd) ? StripHtml(dd.GetString() ?? string.Empty) : string.Empty,
                ReleaseDate = data.TryGetProperty("release_date", out var rd) && rd.TryGetProperty("date", out var dte) ? (dte.GetString() ?? string.Empty) : string.Empty,
                Creator = BuildGameCreator(data),
                Genre = data.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", gs.EnumerateArray().Take(4).Select(x => x.TryGetProperty("description", out var g) ? g.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                    : string.Empty
            };

            if (data.TryGetProperty("movies", out var movies) && movies.ValueKind == JsonValueKind.Array && movies.GetArrayLength() > 0)
            {
                var movie = movies[0];
                var mp4 = movie.TryGetProperty("mp4", out var mp4Obj) && mp4Obj.TryGetProperty("max", out var max) ? (max.GetString() ?? string.Empty) : string.Empty;
                var webm = movie.TryGetProperty("webm", out var webmObj) && webmObj.TryGetProperty("max", out var wmax) ? (wmax.GetString() ?? string.Empty) : string.Empty;
                extras.TrailerUrl = FirstNonEmpty(mp4, webm);
            }

            if (data.TryGetProperty("screenshots", out var shots) && shots.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in shots.EnumerateArray().Take(10))
                {
                    if (s.TryGetProperty("path_full", out var pf))
                    {
                        var u = NormalizePosterUrl(pf.GetString());
                        if (!string.IsNullOrWhiteSpace(u))
                        {
                            extras.Images.Add(u);
                        }
                    }
                }
            }

            return extras;
        }
        catch
        {
            return new DetailExtras();
        }
    }

    internal static string BuildGameCreator(JsonElement data)
    {
        var developers = data.TryGetProperty("developers", out var dev) && dev.ValueKind == JsonValueKind.Array
            ? string.Join(", ", dev.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
            : string.Empty;
        var publishers = data.TryGetProperty("publishers", out var pub) && pub.ValueKind == JsonValueKind.Array
            ? string.Join(", ", pub.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
            : string.Empty;

        if (!string.IsNullOrWhiteSpace(developers) && !string.IsNullOrWhiteSpace(publishers))
        {
            return $"Dev: {developers} | Pub: {publishers}";
        }

        return FirstNonEmpty(developers, publishers);
    }

    internal async Task<DetailExtras> FetchAnimeExtrasAsync(string name)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var searchUrl = $"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(name)}&limit=1&sfw=true";
        try
        {
            await using var stream = await client.GetStreamAsync(searchUrl);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            {
                return new DetailExtras();
            }

            var first = items[0];
            if (!first.TryGetProperty("mal_id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
            {
                return new DetailExtras();
            }
            var malId = idEl.GetInt32();

            var fullUrl = $"https://api.jikan.moe/v4/anime/{malId}/full";
            var charsUrl = $"https://api.jikan.moe/v4/anime/{malId}/characters";

            var fullTask = client.GetStreamAsync(fullUrl);
            var charsTask = client.GetStreamAsync(charsUrl);
            await Task.WhenAll(fullTask, charsTask);

            var extras = new DetailExtras();

            await using (var fstream = await fullTask)
            using (var fdoc = await JsonDocument.ParseAsync(fstream))
            {
                if (fdoc.RootElement.TryGetProperty("data", out var data))
                {
                    extras.Summary = data.TryGetProperty("synopsis", out var syn) ? (syn.GetString() ?? string.Empty) : string.Empty;
                    extras.ReleaseDate = data.TryGetProperty("aired", out var aired) && aired.TryGetProperty("from", out var from) ? (from.GetString() ?? string.Empty) : string.Empty;
                    extras.Creator = data.TryGetProperty("studios", out var studios) && studios.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", studios.EnumerateArray().Take(3).Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                        : string.Empty;
                    extras.Genre = data.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", gs.EnumerateArray().Take(4).Select(x => x.TryGetProperty("name", out var n) ? n.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                        : string.Empty;
                    if (data.TryGetProperty("trailer", out var tr))
                    {
                        var embed = tr.TryGetProperty("embed_url", out var eu) ? (eu.GetString() ?? string.Empty) : string.Empty;
                        var raw = tr.TryGetProperty("url", out var url) ? (url.GetString() ?? string.Empty) : string.Empty;
                        extras.TrailerUrl = FirstNonEmpty(embed, raw);
                    }
                    if (data.TryGetProperty("images", out var images) &&
                        images.TryGetProperty("jpg", out var jpg) &&
                        jpg.TryGetProperty("large_image_url", out var lrg))
                    {
                        var main = NormalizePosterUrl(lrg.GetString());
                        if (!string.IsNullOrWhiteSpace(main))
                        {
                            extras.Images.Add(main);
                        }
                    }
                }
            }

            await using (var cstream = await charsTask)
            using (var cdoc = await JsonDocument.ParseAsync(cstream))
            {
                if (cdoc.RootElement.TryGetProperty("data", out var chars) && chars.ValueKind == JsonValueKind.Array)
                {
                    var ordered = new List<(bool main, int fav, MedyaKisiKartViewModel card)>();
                    foreach (var ch in chars.EnumerateArray())
                    {
                        var roleType = ch.TryGetProperty("role", out var roleEl) ? (roleEl.GetString() ?? string.Empty) : string.Empty;
                        var isMain = string.Equals(roleType, "Main", StringComparison.OrdinalIgnoreCase);
                        var charName = ch.TryGetProperty("character", out var character) && character.TryGetProperty("name", out var cn)
                            ? (cn.GetString() ?? string.Empty)
                            : string.Empty;
                        if (string.IsNullOrWhiteSpace(charName))
                        {
                            continue;
                        }

                        var voiceActors = ch.TryGetProperty("voice_actors", out var vas) && vas.ValueKind == JsonValueKind.Array
                            ? vas
                            : default;
                        var va = default(JsonElement);
                        var hasVa = false;
                        if (voiceActors.ValueKind == JsonValueKind.Array && voiceActors.GetArrayLength() > 0)
                        {
                            foreach (var actor in voiceActors.EnumerateArray())
                            {
                                var langEl = actor.TryGetProperty("language", out var l) ? (l.GetString() ?? string.Empty) : string.Empty;
                                if (string.Equals(langEl, "Japanese", StringComparison.OrdinalIgnoreCase))
                                {
                                    va = actor;
                                    hasVa = true;
                                    break;
                                }
                            }

                            if (!hasVa)
                            {
                                va = voiceActors[0];
                                hasVa = true;
                            }
                        }

                        var voice = hasVa && va.TryGetProperty("person", out var p) && p.TryGetProperty("name", out var pn)
                            ? (pn.GetString() ?? string.Empty)
                            : string.Empty;

                        var vaImg = hasVa &&
                                    va.TryGetProperty("person", out var vp) &&
                                    vp.TryGetProperty("images", out var vim) &&
                                    vim.TryGetProperty("jpg", out var vjpg) &&
                                    vjpg.TryGetProperty("image_url", out var viu)
                            ? (viu.GetString() ?? string.Empty)
                            : string.Empty;

                        var fav = ch.TryGetProperty("character", out var character2) &&
                                  character2.TryGetProperty("favorites", out var fEl) &&
                                  fEl.ValueKind == JsonValueKind.Number
                            ? fEl.GetInt32()
                            : 0;

                        var charImg = ch.TryGetProperty("character", out var character2b) &&
                                      character2b.TryGetProperty("images", out var im) &&
                                      im.TryGetProperty("jpg", out var jpg) &&
                                      jpg.TryGetProperty("image_url", out var iu)
                            ? (iu.GetString() ?? string.Empty)
                            : string.Empty;

                        var card = new MedyaKisiKartViewModel
                        {
                            Ad = string.IsNullOrWhiteSpace(voice) ? charName : voice,
                            Rol = string.IsNullOrWhiteSpace(voice) ? charName : charName,
                            FotografUrl = NormalizePosterUrl(FirstNonEmpty(vaImg, charImg)) ?? string.Empty
                        };

                        ordered.Add((isMain, fav, card));
                    }

                    var cards = ordered
                        .OrderByDescending(x => x.main)
                        .ThenByDescending(x => x.fav)
                        .Select(x => x.card)
                        .Take(10)
                        .ToList();

                    extras.CastCards = cards;
                    extras.Cast = string.Join(", ", cards.Select(x => x.Rol).Where(x => !string.IsNullOrWhiteSpace(x)).Take(8));
                }
            }

            return extras;
        }
        catch
        {
            return new DetailExtras();
        }
    }

    /// <summary>Open Library konu basliklarindan anlamsiz olanlari (ornek: "nyt:bestseller", "Accessible book") ele.</summary>
    internal static bool IsUsefulSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 40 || subject.Contains(':') || subject.Contains('='))
        {
            return false;
        }

        var lower = subject.ToLowerInvariant();
        return !(lower.Contains("accessible") || lower.Contains("protected daisy") || lower.Contains("in library") ||
                 lower.Contains("large type") || lower.Contains("translations") || lower.Contains("reading level") ||
                 lower.StartsWith("open_syllabus") || lower.Contains("lending library") || lower.Contains("long now"));
    }

    /// <summary>Konu alani bos ya da sadece "Yayin: 2021" gibi anlamsizsa true.</summary>
    internal static bool IsMissingSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return true;
        }

        var s = summary.Trim();
        return s.Length < 25 && Regex.IsMatch(s, @"^[\p{L} ]{0,20}:\s*\d{3,4}$");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Text, DateTime At)> BookDescriptionCache = new();

    /// <summary>
    /// Kitabin konusunu bulur: once Turkce (Google Books, dil=tr), sonra Open Library eser aciklamasi,
    /// sonra Google Books (her dil). Bulunamazsa bos doner.
    /// </summary>
    private async Task<string> FetchBookDescriptionCoreAsync(string title, string? author, string lang)
    {
        title = (title ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            return string.Empty;
        }

        var cacheKey = $"{lang}|{title.ToLowerInvariant()}|{(author ?? string.Empty).ToLowerInvariant()}";
        if (BookDescriptionCache.TryGetValue(cacheKey, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromHours(12))
        {
            return hit.Text;
        }

        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(6);

        async Task<string> GoogleAsync(string? langRestrict)
        {
            try
            {
                var q = $"intitle:{title}" + (string.IsNullOrWhiteSpace(author) ? string.Empty : $" inauthor:{author}");
                var url = $"https://www.googleapis.com/books/v1/volumes?q={Uri.EscapeDataString(q)}&maxResults=5&printType=books"
                          + (langRestrict is null ? string.Empty : $"&langRestrict={langRestrict}") + GoogleKeyParam;
                await using var stream = await client.GetStreamAsync(url);
                using var doc = await JsonDocument.ParseAsync(stream);
                if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    return string.Empty;
                }

                foreach (var it in items.EnumerateArray())
                {
                    if (it.TryGetProperty("volumeInfo", out var vi) && vi.TryGetProperty("description", out var d))
                    {
                        var text = CleanDescription(d.GetString());
                        if (text.Length >= 40)
                        {
                            return text;
                        }
                    }
                }
            }
            catch
            {
                // sessizce devam
            }

            return string.Empty;
        }

        async Task<string> OpenLibraryAsync()
        {
            try
            {
                var url = $"https://openlibrary.org/search.json?title={Uri.EscapeDataString(title)}"
                          + (string.IsNullOrWhiteSpace(author) ? string.Empty : $"&author={Uri.EscapeDataString(author)}")
                          + "&sort=editions&limit=4&fields=key";
                var keys = new List<string>();
                await using (var stream = await client.GetStreamAsync(url))
                {
                    using var doc = await JsonDocument.ParseAsync(stream);
                    if (doc.RootElement.TryGetProperty("docs", out var docs) && docs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in docs.EnumerateArray())
                        {
                            var k = d.TryGetProperty("key", out var kk) ? kk.GetString() ?? string.Empty : string.Empty;
                            if (Regex.IsMatch(k, @"^/works/OL\d+W$")) { keys.Add(k); }
                        }
                    }
                }

                foreach (var key in keys)
                {
                    await using var ws = await client.GetStreamAsync($"https://openlibrary.org{key}.json");
                    using var work = await JsonDocument.ParseAsync(ws);
                    if (!work.RootElement.TryGetProperty("description", out var desc))
                    {
                        continue;
                    }

                    var text = CleanDescription(desc.ValueKind == JsonValueKind.String
                        ? desc.GetString()
                        : desc.ValueKind == JsonValueKind.Object && desc.TryGetProperty("value", out var v) ? v.GetString() : null);
                    if (text.Length >= 40)
                    {
                        return text;
                    }
                }
            }
            catch
            {
                // sessizce devam
            }

            return string.Empty;
        }

        // Unlu kitaplar icin Vikipedi ozeti (once kullanicinin dili)
        async Task<string> WikipediaAsync(string wikiLang)
        {
            try
            {
                var search = $"https://{wikiLang}.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit=3&srsearch="
                             + Uri.EscapeDataString(title + (string.IsNullOrWhiteSpace(author) ? string.Empty : " " + author));
                using var req = new HttpRequestMessage(HttpMethod.Get, search);
                req.Headers.UserAgent.ParseAdd("WatchlyCatalog/1.0");
                using var res = await client.SendAsync(req);
                if (!res.IsSuccessStatusCode) { return string.Empty; }
                using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync());
                if (!doc.RootElement.TryGetProperty("query", out var q) || !q.TryGetProperty("search", out var hits))
                {
                    return string.Empty;
                }

                var wantTitle = NormalizeForMatch(title);
                foreach (var hit in hits.EnumerateArray())
                {
                    var pageTitle = hit.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    var norm = NormalizeForMatch(pageTitle);
                    // Sayfa basligi kitap adini icermeli (yazarin kendi sayfasina gitmesin)
                    if (norm.Length == 0 || !(norm.Contains(wantTitle) || wantTitle.Contains(norm)))
                    {
                        continue;
                    }

                    using var sreq = new HttpRequestMessage(HttpMethod.Get,
                        $"https://{wikiLang}.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(pageTitle.Replace(' ', '_'))}");
                    sreq.Headers.UserAgent.ParseAdd("WatchlyCatalog/1.0");
                    using var sres = await client.SendAsync(sreq);
                    if (!sres.IsSuccessStatusCode) { continue; }
                    using var sdoc = await JsonDocument.ParseAsync(await sres.Content.ReadAsStreamAsync());
                    if (sdoc.RootElement.TryGetProperty("type", out var type) && type.GetString() == "disambiguation")
                    {
                        continue;
                    }

                    var text = CleanDescription(sdoc.RootElement.TryGetProperty("extract", out var ex) ? ex.GetString() : null);
                    if (text.Length >= 60)
                    {
                        return text;
                    }
                }
            }
            catch
            {
                // sessizce devam
            }

            return string.Empty;
        }

        var trTask = lang == "tr" ? GoogleAsync("tr") : Task.FromResult(string.Empty);
        var wikiTask = WikipediaAsync(lang);
        var olTask = OpenLibraryAsync();
        var anyTask = GoogleAsync(null);
        var wikiEnTask = lang == "tr" ? WikipediaAsync("en") : Task.FromResult(string.Empty);
        await Task.WhenAll(trTask, wikiTask, olTask, anyTask, wikiEnTask);

        var result = FirstNonEmpty(trTask.Result, wikiTask.Result, olTask.Result, anyTask.Result, wikiEnTask.Result);
        if (BookDescriptionCache.Count > 20_000)
        {
            BookDescriptionCache.Clear();
        }

        // Bos sonuc kisa sure saklansin (kota/ag hatasi gecince tekrar denensin)
        BookDescriptionCache[cacheKey] = (result, result.Length == 0 ? DateTime.UtcNow.AddHours(-11) : DateTime.UtcNow);
        return result;
    }

    private static string NormalizeForMatch(string value)
    {
        var lower = value.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(lower.Length);
        foreach (var ch in lower)
        {
            if (char.IsLetterOrDigit(ch)) { sb.Append(ch == 'ı' ? 'i' : ch); }
        }

        return sb.ToString();
    }

    private static string CleanDescription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // HTML etiketlerini ve Open Library'nin "([source][1])" gibi link artiklarini temizle
        var s = Regex.Replace(text, @"<[^>]+>", " ");
        s = Regex.Replace(s, @"\[[^\]]*\]\[\d+\]", string.Empty);
        s = Regex.Replace(s, @"-{5,}.*$", string.Empty, RegexOptions.Singleline);
        s = System.Net.WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 2900 ? s[..2900] + "..." : s;
    }

    internal async Task<DetailExtras> FetchBookExtrasAsync(string name)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://openlibrary.org/search.json?title={Uri.EscapeDataString(name)}&limit=1";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("docs", out var docs) ||
                docs.ValueKind != JsonValueKind.Array ||
                docs.GetArrayLength() == 0)
            {
                return new DetailExtras();
            }

            var first = docs[0];
            var year = first.TryGetProperty("first_publish_year", out var y) && y.ValueKind == JsonValueKind.Number
                ? y.GetInt32().ToString()
                : string.Empty;
            var author = first.TryGetProperty("author_name", out var an) && an.ValueKind == JsonValueKind.Array && an.GetArrayLength() > 0
                ? (an[0].GetString() ?? string.Empty)
                : string.Empty;
            var subject = first.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.Array
                ? string.Join(", ", s.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(IsUsefulSubject).Take(3))
                : string.Empty;
            var summary = first.TryGetProperty("first_sentence", out var fs)
                ? fs.ValueKind == JsonValueKind.Array ? (fs.GetArrayLength() > 0 ? (fs[0].GetString() ?? string.Empty) : string.Empty) : (fs.GetString() ?? string.Empty)
                : string.Empty;

            var cover = string.Empty;
            if (first.TryGetProperty("cover_i", out var ci) && ci.ValueKind == JsonValueKind.Number)
            {
                cover = $"https://covers.openlibrary.org/b/id/{ci.GetInt32()}-L.jpg";
            }

            var authorPhoto = string.Empty;
            if (first.TryGetProperty("author_key", out var ak) && ak.ValueKind == JsonValueKind.Array && ak.GetArrayLength() > 0)
            {
                var key = ak[0].GetString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    authorPhoto = $"https://covers.openlibrary.org/a/olid/{key}-M.jpg";
                }
            }

            var cards = new List<MedyaKisiKartViewModel>();
            if (!string.IsNullOrWhiteSpace(author))
            {
                cards.Add(new MedyaKisiKartViewModel
                {
                    Ad = author,
                    Rol = "Yazar",
                    FotografUrl = NormalizePosterUrl(authorPhoto) ?? string.Empty
                });
            }

            var description = await FetchBookDescriptionAsync(name, author, "tr");
            return new DetailExtras
            {
                Summary = string.IsNullOrWhiteSpace(description) ? summary : description,
                Genre = subject,
                ReleaseDate = year,
                Creator = author,
                Cast = author,
                Images = string.IsNullOrWhiteSpace(cover) ? new List<string>() : new List<string> { cover },
                CastCards = cards
            };
        }
        catch
        {
            return new DetailExtras();
        }
    }

    internal static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return string.Empty;
    }

    internal static string ToEmbedUrl(string? url)
    {
        var u = (url ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(u))
        {
            return string.Empty;
        }

        if (IsDirectVideo(u))
        {
            return u;
        }

        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("youtube.com") || host.Contains("youtu.be") || host.Contains("youtube-nocookie.com"))
        {
            var id = ExtractYoutubeVideoId(uri);
            if (!string.IsNullOrWhiteSpace(id))
            {
                return $"https://www.youtube-nocookie.com/embed/{id}?rel=0";
            }
        }

        return string.Empty;
    }

    internal static bool IsDirectVideo(string? url)
    {
        var u = (url ?? string.Empty).ToLowerInvariant();
        return u.EndsWith(".mp4") || u.EndsWith(".webm") || u.Contains(".mp4?");
    }

    internal static string ExtractYoutubeVideoId(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("youtu.be"))
        {
            return uri.AbsolutePath.Trim('/').Split('/').FirstOrDefault() ?? string.Empty;
        }

        if (uri.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath["/embed/".Length..].Split('/').FirstOrDefault() ?? string.Empty;
        }

        if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath["/shorts/".Length..].Split('/').FirstOrDefault() ?? string.Empty;
        }

        var query = uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('=', 2))
            .FirstOrDefault(x => x.Length == 2 && x[0].Equals("v", StringComparison.OrdinalIgnoreCase));
        return query?.Length == 2 ? Uri.UnescapeDataString(query[1]) : string.Empty;
    }

    internal class DetailExtras
    {
        public string Summary { get; set; } = string.Empty;
        public string Genre { get; set; } = string.Empty;
        public string ReleaseDate { get; set; } = string.Empty;
        public string Creator { get; set; } = string.Empty;
        public string Cast { get; set; } = string.Empty;
        public string TrailerUrl { get; set; } = string.Empty;
        public List<string> Images { get; set; } = new();
        public List<MedyaKisiKartViewModel> CastCards { get; set; } = new();
    }

    internal static bool NeedsExtraFallback(MedyaKategori kategori, DetailExtras extras)
    {
        return kategori switch
        {
            MedyaKategori.Film or MedyaKategori.Dizi or MedyaKategori.CizgiFilm =>
                string.IsNullOrWhiteSpace(extras.ReleaseDate) || string.IsNullOrWhiteSpace(extras.Creator) || extras.CastCards.Count == 0,
            MedyaKategori.Manga =>
                string.IsNullOrWhiteSpace(extras.ReleaseDate) || string.IsNullOrWhiteSpace(extras.Creator),
            _ => string.IsNullOrWhiteSpace(extras.Summary)
        };
    }

    // ---- Canli kaynak onbellegi: ayni eserin detayi tekrar acilinca dis servislere gidilmez ----
    // Yukleme kendi DI kapsaminda calisir: istek zaman asimiyla erken donse bile is arka planda
    // bitip onbellege yazilir ve istegin DbContext'ine dokunmaz.
    private async Task<T> Cached<T>(string key, Func<LiveCatalogService, Task<T>> load, Func<T, bool> isEmpty)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        if (_cache.TryGetValue(key + ":task", out Task<T>? running) && running is not null) return await running;
        var task = Task.Run(async () =>
        {
            using var scope = _scopes.CreateScope();
            return await load(scope.ServiceProvider.GetRequiredService<LiveCatalogService>());
        });
        _cache.Set(key + ":task", task, TimeSpan.FromMinutes(1));
        T value;
        try { value = await task; }
        finally { _cache.Remove(key + ":task"); }
        _cache.Set(key, value, new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = isEmpty(value) ? TimeSpan.FromMinutes(15) : TimeSpan.FromHours(12),
        });
        return value;
    }

    /// <summary>Gorevi en fazla <paramref name="limit"/> kadar bekler; gecerse yedek deger doner (gorev arka planda surer).</summary>
    internal static async Task<T> WithDeadline<T>(Task<T> task, TimeSpan limit, T fallback)
    {
        var done = await Task.WhenAny(task, Task.Delay(limit));
        if (done == task) { try { return await task; } catch { return fallback; } }
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return fallback;
    }

    private static string K(params object?[] parts) => "live:" + string.Join("|", parts.Select(p => (p?.ToString() ?? "").Trim().ToLowerInvariant()));

    internal Task<DetailExtras> FetchDetailExtrasAsync(MedyaKategori kategori, string name, string lang) =>
        Cached(K("extras", kategori, name, lang), svc => svc.FetchDetailExtrasCoreAsync(kategori, name, lang),
            x => string.IsNullOrWhiteSpace(x.Summary) && x.Images.Count == 0 && x.CastCards.Count == 0);

    internal Task<List<CatalogSuggestionViewModel>> BuildSimilarSuggestionsAsync(MedyaKategori kategori, string name, string? genre, string lang) =>
        Cached(K("similar", kategori, name, genre, lang), svc => svc.BuildSimilarSuggestionsCoreAsync(kategori, name, genre, lang), x => x.Count == 0);

    internal Task<List<CatalogSuggestionViewModel>> SearchByCategoryAsync(MedyaKategori kategori, string query, string lang) =>
        Cached(K("search", kategori, query, lang), svc => svc.SearchByCategoryCoreAsync(kategori, query, lang), x => x.Count == 0);

    internal Task<string> FetchBookDescriptionAsync(string title, string? author, string lang) =>
        Cached(K("bookdesc", title, author, lang), svc => svc.FetchBookDescriptionCoreAsync(title, author, lang), string.IsNullOrWhiteSpace);

    internal static DetailExtras MergeExtras(DetailExtras a, DetailExtras b)
    {
        var merged = new DetailExtras
        {
            Summary = string.IsNullOrWhiteSpace(a.Summary) ? b.Summary : a.Summary,
            Genre = string.IsNullOrWhiteSpace(a.Genre) ? b.Genre : a.Genre,
            ReleaseDate = string.IsNullOrWhiteSpace(a.ReleaseDate) ? b.ReleaseDate : a.ReleaseDate,
            Creator = string.IsNullOrWhiteSpace(a.Creator) ? b.Creator : a.Creator,
            Cast = string.IsNullOrWhiteSpace(a.Cast) ? b.Cast : a.Cast,
            TrailerUrl = string.IsNullOrWhiteSpace(a.TrailerUrl) ? b.TrailerUrl : a.TrailerUrl,
            Images = a.Images.Count > 0 ? a.Images : b.Images,
            CastCards = a.CastCards.Count > 0 ? a.CastCards : b.CastCards
        };
        return merged;
    }

    internal static string? NormalizePosterUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var v = value.Trim();
        if (v.StartsWith("//"))
        {
            return $"https:{v}";
        }

        return v;
    }

    private async Task<List<CatalogSuggestionViewModel>> SearchByCategoryCoreAsync(MedyaKategori kategori, string query, string lang)
    {
        var all = new List<CatalogSuggestionViewModel>();
        var variants = BuildQueryVariants(query).Take(query.Trim().Length <= 2 ? 1 : 2);
        foreach (var q in variants)
        {
            List<CatalogSuggestionViewModel> part = kategori switch
            {
                MedyaKategori.Anime => await SearchJikanAsync(q, true),
                MedyaKategori.Manga => await SearchJikanAsync(q, false),
                MedyaKategori.Kitap => await SearchBooksAsync(q, comicsOnly: false, lang),
                MedyaKategori.Dizi => await SearchTvMazeAsync(q),
                MedyaKategori.Film => await SearchMoviesAsync(q),
                MedyaKategori.Oyun => await SearchSteamAsync(q, lang),
                MedyaKategori.CizgiFilm => await SearchCartoonsAsync(q, lang),
                MedyaKategori.CizgiRoman => await SearchComicsAsync(q, lang),
                MedyaKategori.Webtoon => await SearchWebtoonAsync(q, lang),
                _ => new List<CatalogSuggestionViewModel>()
            };

            all.AddRange(part);
            if (all.Count >= 60)
            {
                break;
            }
        }

        var ranked = RankFuzzy(query, all)
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .ToList();
        return await LocalizeCatalogItemsAsync(ranked, lang);
    }

    internal static IEnumerable<string> BuildQueryVariants(string query)
    {
        var q = (query ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(q))
        {
            return Array.Empty<string>();
        }

        var set = new List<string> { q };
        if (q.Length > 3)
        {
            set.Add(q[..^1]);
        }

        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length >= 2)
        {
            set.Add(string.Join(' ', words.Take(1)));
            set.Add(string.Join(' ', words.Take(2)));
        }

        return set
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchJikanAsync(string query, bool anime)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);

        var endpoint = anime ? "anime" : "manga";
        var url = $"https://api.jikan.moe/v4/{endpoint}?q={Uri.EscapeDataString(query)}&limit=20&sfw=true";

        var items = await FetchJikanAsync(client, url);
        if (items.Count == 0 && query.Length >= 4)
        {
            var fallback = query[..^1];
            var fallbackUrl = $"https://api.jikan.moe/v4/{endpoint}?q={Uri.EscapeDataString(fallback)}&limit=20&sfw=true";
            items = await FetchJikanAsync(client, fallbackUrl);
        }

        return RankFuzzy(query, items);
    }

    internal static async Task<List<CatalogSuggestionViewModel>> FetchJikanAsync(HttpClient client, string url)
    {
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in data.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                var englishTitle = item.TryGetProperty("title_english", out var te) ? (te.GetString() ?? string.Empty) : string.Empty;
                var synopsis = item.TryGetProperty("synopsis", out var s) ? (s.GetString() ?? string.Empty) : string.Empty;
                var score = item.TryGetProperty("score", out var sc) && sc.ValueKind == JsonValueKind.Number
                    ? sc.GetDouble().ToString("0.0")
                    : string.Empty;
                var genres = string.Empty;
                if (item.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array)
                {
                    genres = string.Join(", ",
                        gs.EnumerateArray()
                            .Take(3)
                            .Select(x => x.TryGetProperty("name", out var gn) ? gn.GetString() : null)
                            .Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                string poster = string.Empty;
                if (item.TryGetProperty("images", out var images) &&
                    images.TryGetProperty("jpg", out var jpg) &&
                    jpg.TryGetProperty("image_url", out var imageUrl))
                {
                    poster = imageUrl.GetString() ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var malId = item.TryGetProperty("mal_id", out var malEl) && malEl.ValueKind == JsonValueKind.Number
                    ? malEl.GetInt32().ToString()
                    : string.Empty;
                var jikanYear = item.TryGetProperty("year", out var yEl) && yEl.ValueKind == JsonValueKind.Number
                    ? yEl.GetInt32().ToString()
                    : string.Empty;

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = englishTitle,
                    Genre = genres,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = synopsis,
                    Score = score,
                    Price = string.Empty,
                    Year = jikanYear,
                    Source = url.Contains("/v4/manga", StringComparison.OrdinalIgnoreCase) ? "mal_manga" : "mal_anime",
                    SourceId = malId
                });
            }

            return list;
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal static List<CatalogSuggestionViewModel> RankFuzzy(string query, List<CatalogSuggestionViewModel> source)
    {
        static string Normalize(string v)
        {
            var s = (v ?? string.Empty).Trim().ToLowerInvariant();
            return new string(s.Where(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch)).ToArray());
        }

        var q = Normalize(query);
        if (string.IsNullOrWhiteSpace(q))
        {
            return new List<CatalogSuggestionViewModel>();
        }

        return source
            .Select(x =>
            {
                var primary = Normalize(x.Name);
                var alt = Normalize(x.AltName);
                var best = Similarity(q, primary);
                if (!string.IsNullOrWhiteSpace(alt))
                {
                    best = Math.Max(best, Similarity(q, alt));
                }

                // Yazar / yapimci adiyla arama (ornek: "dante" -> Dante'nin kitaplari)
                var creator = Normalize(x.Creator);
                if (creator.Length > 0 && q.Length >= 3)
                {
                    var cWords = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (creator.Contains(q, StringComparison.Ordinal) ||
                        (cWords.Length > 0 && cWords.All(w => creator.Contains(w, StringComparison.Ordinal))))
                    {
                        best = Math.Max(best, 0.9);
                    }
                }

                if (primary.Contains(q, StringComparison.Ordinal))
                {
                    best = Math.Max(best, 0.99);
                }
                else
                {
                    var qWords = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (qWords.Length > 0 && qWords.All(w => primary.Contains(w, StringComparison.Ordinal)))
                    {
                        best = Math.Max(best, 0.92);
                    }
                    if (qWords.Length > 0 && qWords.Any(w => primary.StartsWith(w, StringComparison.Ordinal)))
                    {
                        best = Math.Max(best, 0.65);
                    }
                }

                return new { Item = x, Score = best };
            })
            .Where(x => x.Score >= 0.10)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Item.Name)
            .Select(x => x.Item)
            .ToList();
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchBooksAsync(string query, bool comicsOnly, string lang)
    {
        // Baslik aramasi ve yazar aramasi ayni anda
        var openTask = SearchOpenLibraryAsync(query, lang);
        var openAuthorTask = query.Trim().Length >= 3 ? SearchOpenLibraryAsync(query, lang, byAuthor: true) : Task.FromResult(new List<CatalogSuggestionViewModel>());
        var googleTask = SearchGoogleBooksAsync(query, comicsOnly, lang);
        var googleAuthorTask = !comicsOnly && query.Trim().Length >= 3 ? SearchGoogleBooksAsync(query, false, lang, byAuthor: true) : Task.FromResult(new List<CatalogSuggestionViewModel>());
        await Task.WhenAll(openTask, openAuthorTask, googleTask, googleAuthorTask);

        var merged = openTask.Result.Concat(googleTask.Result).Concat(openAuthorTask.Result).Concat(googleAuthorTask.Result)
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .ToList();

        if (comicsOnly)
        {
            var filtered = merged
                .Where(x =>
                    (x.Genre ?? string.Empty).Contains("comic", StringComparison.OrdinalIgnoreCase) ||
                    (x.Genre ?? string.Empty).Contains("graphic", StringComparison.OrdinalIgnoreCase) ||
                    (x.Genre ?? string.Empty).Contains("manga", StringComparison.OrdinalIgnoreCase) ||
                    (x.Genre ?? string.Empty).Contains("manhwa", StringComparison.OrdinalIgnoreCase) ||
                    (x.Name ?? string.Empty).Contains("comic", StringComparison.OrdinalIgnoreCase) ||
                    (x.Name ?? string.Empty).Contains("webtoon", StringComparison.OrdinalIgnoreCase) ||
                    (x.Name ?? string.Empty).Contains("batman", StringComparison.OrdinalIgnoreCase) ||
                    (x.Summary ?? string.Empty).Contains("comic", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (filtered.Count > 0)
            {
                merged = filtered;
            }
        }

        return RankFuzzy(query, merged);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchGoogleBooksAsync(string query, bool comicsOnly, string lang, bool byAuthor = false)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var q = byAuthor ? $"inauthor:\"{query.Replace("\"", string.Empty)}\""
              : comicsOnly ? $"{query} comic graphic novel manga manhwa webtoon" : query;
        var url = $"https://www.googleapis.com/books/v1/volumes?q={Uri.EscapeDataString(q)}&maxResults=20&printType=books"
                  + (byAuthor ? "&orderBy=relevance" : string.Empty) + GoogleKeyParam;
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("volumeInfo", out var vi))
                {
                    continue;
                }

                var title = vi.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var author = string.Empty;
                if (vi.TryGetProperty("authors", out var authors) && authors.ValueKind == JsonValueKind.Array)
                {
                    author = string.Join(", ", authors.EnumerateArray().Take(2).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                var genre = string.Empty;
                if (vi.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
                {
                    genre = string.Join(", ", categories.EnumerateArray().Take(3).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                var summary = vi.TryGetProperty("description", out var d) ? (d.GetString() ?? string.Empty) : string.Empty;
                var releaseDate = vi.TryGetProperty("publishedDate", out var pd) ? (pd.GetString() ?? string.Empty) : string.Empty;
                var publisher = vi.TryGetProperty("publisher", out var pub) ? (pub.GetString() ?? string.Empty) : string.Empty;
                var poster = string.Empty;
                if (vi.TryGetProperty("imageLinks", out var il) &&
                    (il.TryGetProperty("thumbnail", out var th) || il.TryGetProperty("smallThumbnail", out th)))
                {
                    poster = th.GetString() ?? string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(poster))
                {
                    poster = poster.Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = author,
                    Genre = genre,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = summary,
                    Score = string.Empty,
                    Price = string.Empty,
                    ReleaseDate = releaseDate,
                    Year = releaseDate.Length >= 4 ? releaseDate[..4] : string.Empty,
                    // Kitaplarda "yapimci" yazardir (yayinevi degil): yazar adiyla arama bunun uzerinden calisir
                    Creator = string.IsNullOrWhiteSpace(author) ? publisher : author
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchCartoonsAsync(string query, string lang)
    {
        var tvTask = SearchTvMazeAsync(query);
        var tvAnimationTask = SearchTvMazeAsync($"{query} animation");
        var moviesTask = SearchMoviesAsync(query);
        var moviesAnimationTask = SearchMoviesAsync($"{query} animation");
        var moviesStudiosTask = SearchMoviesAsync($"{query} disney pixar dreamworks illumination sony animation warner animation nickelodeon cartoon network");
        var local = SearchLocalCartoons(query, lang);

        await Task.WhenAll(tvTask, tvAnimationTask, moviesTask, moviesAnimationTask, moviesStudiosTask);

        var merged = tvTask.Result
            .Concat(tvAnimationTask.Result)
            .Concat(moviesTask.Result)
            .Concat(moviesAnimationTask.Result)
            .Concat(moviesStudiosTask.Result)
            .Concat(local)
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .ToList();

        var filtered = merged
            .Where(x =>
                (x.Genre ?? string.Empty).Contains("animation", StringComparison.OrdinalIgnoreCase) ||
                (x.Genre ?? string.Empty).Contains("cartoon", StringComparison.OrdinalIgnoreCase) ||
                (x.Genre ?? string.Empty).Contains("anime", StringComparison.OrdinalIgnoreCase) ||
                (x.Genre ?? string.Empty).Contains("family", StringComparison.OrdinalIgnoreCase) ||
                (x.Summary ?? string.Empty).Contains("animation", StringComparison.OrdinalIgnoreCase) ||
                (x.Summary ?? string.Empty).Contains("animated", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("cartoon", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("anime", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("sponge", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("henry", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("tom", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("jerry", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("disney", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("pixar", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("dreamworks", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("nickelodeon", StringComparison.OrdinalIgnoreCase) ||
                (x.Name ?? string.Empty).Contains("cartoon network", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return RankFuzzy(query, filtered.Count > 0 ? filtered : merged);
    }

    private const string OpenLibraryFields = "key,title,author_name,first_publish_year,cover_i,edition_key,isbn,subject,first_sentence";

    internal async Task<List<CatalogSuggestionViewModel>> SearchOpenLibraryAsync(string query, string lang, bool byAuthor = false)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = byAuthor
            ? $"https://openlibrary.org/search.json?author={Uri.EscapeDataString(query)}&sort=editions&limit=20&fields={OpenLibraryFields}"
            : $"https://openlibrary.org/search.json?q={Uri.EscapeDataString(query)}&limit=20&fields={OpenLibraryFields}";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("docs", out var docs) || docs.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in docs.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var author = string.Empty;
                if (item.TryGetProperty("author_name", out var authors) &&
                    authors.ValueKind == JsonValueKind.Array &&
                    authors.GetArrayLength() > 0)
                {
                    author = authors[0].GetString() ?? string.Empty;
                }

                var year = string.Empty;
                if (item.TryGetProperty("first_publish_year", out var y) && y.ValueKind == JsonValueKind.Number)
                {
                    year = y.GetInt32().ToString();
                }

                var summary = string.Empty;
                if (item.TryGetProperty("first_sentence", out var fs))
                {
                    if (fs.ValueKind == JsonValueKind.String)
                    {
                        summary = fs.GetString() ?? string.Empty;
                    }
                    else if (fs.ValueKind == JsonValueKind.Array && fs.GetArrayLength() > 0)
                    {
                        summary = fs[0].GetString() ?? string.Empty;
                    }
                }
                var subjects = string.Empty;
                if (item.TryGetProperty("subject", out var subj) && subj.ValueKind == JsonValueKind.Array)
                {
                    subjects = string.Join(", ", subj.EnumerateArray()
                        .Select(x => x.GetString() ?? string.Empty)
                        .Where(IsUsefulSubject)
                        .Take(3));
                }

                var cover = string.Empty;
                if (item.TryGetProperty("cover_i", out var coverId) && coverId.ValueKind == JsonValueKind.Number)
                {
                    cover = $"https://covers.openlibrary.org/b/id/{coverId.GetInt32()}-M.jpg";
                }
                else if (item.TryGetProperty("edition_key", out var editions) &&
                         editions.ValueKind == JsonValueKind.Array &&
                         editions.GetArrayLength() > 0)
                {
                    var edition = editions[0].GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(edition))
                    {
                        cover = $"https://covers.openlibrary.org/b/olid/{edition}-M.jpg";
                    }
                }
                else if (item.TryGetProperty("isbn", out var isbns) &&
                         isbns.ValueKind == JsonValueKind.Array &&
                         isbns.GetArrayLength() > 0)
                {
                    var isbn = isbns[0].GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(isbn))
                    {
                        cover = $"https://covers.openlibrary.org/b/isbn/{isbn}-M.jpg";
                    }
                }

                var workKey = item.TryGetProperty("key", out var keyEl) ? (keyEl.GetString() ?? string.Empty) : string.Empty;
                workKey = workKey.Replace("/works/", string.Empty, StringComparison.OrdinalIgnoreCase);

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = author,
                    Genre = subjects,
                    PosterUrl = NormalizePosterUrl(cover) ?? string.Empty,
                    Summary = summary,
                    Score = string.Empty,
                    Price = string.Empty,
                    ReleaseDate = year,
                    Year = year,
                    Creator = author,
                    Source = string.IsNullOrWhiteSpace(workKey) ? string.Empty : "openlibrary",
                    SourceId = workKey
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchTvMazeAsync(string query)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://api.tvmaze.com/search/shows?q={Uri.EscapeDataString(query)}";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (!row.TryGetProperty("show", out var show))
                {
                    continue;
                }

                var title = show.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var genres = string.Empty;
                if (show.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array)
                {
                    genres = string.Join(", ", gs.EnumerateArray().Take(3).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                }
                var summary = show.TryGetProperty("summary", out var sm) ? (sm.GetString() ?? string.Empty) : string.Empty;
                summary = StripHtml(summary);
                var releaseDate = show.TryGetProperty("premiered", out var pr) ? (pr.GetString() ?? string.Empty) : string.Empty;
                var creator = string.Empty;
                if (show.TryGetProperty("network", out var network) &&
                    network.TryGetProperty("name", out var networkName))
                {
                    creator = networkName.GetString() ?? string.Empty;
                }
                else if (show.TryGetProperty("webChannel", out var webChannel) &&
                         webChannel.TryGetProperty("name", out var webChannelName))
                {
                    creator = webChannelName.GetString() ?? string.Empty;
                }

                var rating = string.Empty;
                if (show.TryGetProperty("rating", out var ratingObj) &&
                    ratingObj.TryGetProperty("average", out var avg) &&
                    avg.ValueKind == JsonValueKind.Number)
                {
                    rating = avg.GetDouble().ToString("0.0");
                }

                var poster = string.Empty;
                if (show.TryGetProperty("image", out var imageObj) &&
                    imageObj.TryGetProperty("medium", out var medium))
                {
                    poster = medium.GetString() ?? string.Empty;
                }

                var tvmazeId = show.TryGetProperty("id", out var tmIdEl) && tmIdEl.ValueKind == JsonValueKind.Number
                    ? tmIdEl.GetInt32().ToString()
                    : string.Empty;
                var tvExternal = new Dictionary<string, string>();
                if (show.TryGetProperty("externals", out var externals) && externals.ValueKind == JsonValueKind.Object)
                {
                    if (externals.TryGetProperty("imdb", out var imdbEl) && imdbEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(imdbEl.GetString()))
                    {
                        tvExternal["imdb"] = imdbEl.GetString()!;
                    }
                    if (externals.TryGetProperty("thetvdb", out var tvdbEl) && tvdbEl.ValueKind == JsonValueKind.Number)
                    {
                        tvExternal["tvdb"] = tvdbEl.GetInt32().ToString();
                    }
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = genres,
                    Genre = genres,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = summary,
                    Score = rating,
                    Price = string.Empty,
                    ReleaseDate = releaseDate,
                    Year = releaseDate.Length >= 4 ? releaseDate[..4] : string.Empty,
                    Creator = creator,
                    Source = string.IsNullOrWhiteSpace(tvmazeId) ? string.Empty : "tvmaze",
                    SourceId = tvmazeId,
                    ExternalIds = tvExternal
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchMoviesAsync(string query)
    {
        var normalized = (query ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is "film" or "flim" or "movie")
        {
            return await SearchYtsPopularAsync();
        }

        var ytsTask = SearchYtsAsync(query);
        var omdbTask = SearchOmdbAsync(query);
        var itunesTask = SearchItunesMoviesAsync(query);
        var imdbTask = SearchImdbSuggestionsAsync(query);
        await Task.WhenAll(ytsTask, omdbTask, itunesTask, imdbTask);

        var merged = ytsTask.Result
            .Concat(omdbTask.Result)
            .Concat(itunesTask.Result)
            .Concat(imdbTask.Result)
            .Concat(SearchLocalMovies(query))
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .ToList();

        return RankFuzzy(query, merged);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchYtsPopularAsync()
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = "https://yts.mx/api/v2/list_movies.json?limit=20&sort_by=rating";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("movies", out var movies) ||
                movies.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in movies.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var score = item.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble().ToString("0.0") : string.Empty;
                var poster = item.TryGetProperty("medium_cover_image", out var p) ? (p.GetString() ?? string.Empty) : string.Empty;
                var summary = item.TryGetProperty("summary", out var sm) ? (sm.GetString() ?? string.Empty) : string.Empty;
                var year = item.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32().ToString() : string.Empty;
                var genres = string.Empty;
                if (item.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array)
                {
                    genres = string.Join(", ", gs.EnumerateArray().Take(3).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    Genre = genres,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = summary,
                    Score = score,
                    ReleaseDate = year,
                    Creator = "YTS"
                });
            }

            return list;
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchYtsAsync(string query)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://yts.mx/api/v2/list_movies.json?query_term={Uri.EscapeDataString(query)}&limit=20&sort_by=rating";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("movies", out var movies) ||
                movies.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in movies.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var year = item.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32().ToString() : string.Empty;
                var score = item.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble().ToString("0.0") : string.Empty;
                var poster = item.TryGetProperty("medium_cover_image", out var p) ? (p.GetString() ?? string.Empty) : string.Empty;
                var summary = item.TryGetProperty("summary", out var sm) ? (sm.GetString() ?? string.Empty) : string.Empty;
                var genres = string.Empty;
                if (item.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array)
                {
                    genres = string.Join(", ", gs.EnumerateArray().Take(3).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = year,
                    Genre = genres,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = summary,
                    Score = score,
                    Price = string.Empty,
                    ReleaseDate = year,
                    Creator = "YTS"
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchOmdbAsync(string query)
    {
        var apiKey = Environment.GetEnvironmentVariable("OMDB_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new List<CatalogSuggestionViewModel>();
        }

        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://www.omdbapi.com/?apikey={Uri.EscapeDataString(apiKey)}&s={Uri.EscapeDataString(query)}&type=movie";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("Search", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in items.EnumerateArray())
            {
                var title = item.TryGetProperty("Title", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var year = item.TryGetProperty("Year", out var y) ? (y.GetString() ?? string.Empty) : string.Empty;
                var poster = item.TryGetProperty("Poster", out var p) ? (p.GetString() ?? string.Empty) : string.Empty;
                var imdbId = item.TryGetProperty("imdbID", out var imdb) ? (imdb.GetString() ?? string.Empty) : string.Empty;

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = year,
                    Genre = string.Empty,
                    PosterUrl = NormalizePosterUrl(poster == "N/A" ? string.Empty : poster) ?? string.Empty,
                    Summary = string.Empty,
                    Score = string.Empty,
                    Price = string.Empty,
                    ReleaseDate = year,
                    Year = year.Length >= 4 ? year[..4] : string.Empty,
                    DetailUrl = string.IsNullOrWhiteSpace(imdbId) ? string.Empty : $"https://www.imdb.com/title/{imdbId}/",
                    Source = string.IsNullOrWhiteSpace(imdbId) ? string.Empty : "imdb",
                    SourceId = imdbId
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchItunesMoviesAsync(string query)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(query)}&entity=movie&limit=20&country=us";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in items.EnumerateArray())
            {
                var title = item.TryGetProperty("trackName", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var poster = item.TryGetProperty("artworkUrl100", out var p) ? (p.GetString() ?? string.Empty) : string.Empty;
                if (!string.IsNullOrWhiteSpace(poster))
                {
                    poster = poster.Replace("100x100bb", "300x300bb", StringComparison.OrdinalIgnoreCase);
                }

                var genre = item.TryGetProperty("primaryGenreName", out var g) ? (g.GetString() ?? string.Empty) : string.Empty;
                var summary = item.TryGetProperty("longDescription", out var ld)
                    ? (ld.GetString() ?? string.Empty)
                    : (item.TryGetProperty("shortDescription", out var sd) ? (sd.GetString() ?? string.Empty) : string.Empty);
                var releaseDate = item.TryGetProperty("releaseDate", out var rd) ? (rd.GetString() ?? string.Empty) : string.Empty;
                var creator = item.TryGetProperty("artistName", out var an) ? (an.GetString() ?? string.Empty) : string.Empty;
                var trailer = item.TryGetProperty("previewUrl", out var pv) ? (pv.GetString() ?? string.Empty) : string.Empty;

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = string.Empty,
                    Genre = genre,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = summary,
                    Score = string.Empty,
                    Price = string.Empty,
                    ReleaseDate = releaseDate,
                    Creator = creator,
                    TrailerUrl = trailer
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchSteamAsync(string query, string lang)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var en = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var storeLang = en ? "english" : "turkish";
        var cc = en ? "us" : "tr";
        var url = $"https://store.steampowered.com/api/storesearch?term={Uri.EscapeDataString(query)}&l={storeLang}&cc={cc}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Watchly/1.0");
            using var res = await client.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            await using var stream = await res.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return await SearchSteamCommunityAppsAsync(query, lang);
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in items.EnumerateArray())
            {
                var title = item.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var appId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                    ? idEl.GetInt32()
                    : 0;

                var price = string.Empty;
                if (item.TryGetProperty("price", out var pr) && pr.ValueKind == JsonValueKind.Object &&
                    pr.TryGetProperty("final", out var finalPrice) && finalPrice.ValueKind == JsonValueKind.Number)
                {
                    price = en
                        ? $"${finalPrice.GetInt32() / 100.0:0.00}"
                        : $"?{finalPrice.GetInt32() / 100.0:0.00}";
                }
                else if (item.TryGetProperty("is_free", out var isFree) && isFree.ValueKind == JsonValueKind.True)
                {
                    price = en ? "Free" : "Ucretsiz";
                }
                var score = string.Empty;
                if (item.TryGetProperty("review_score", out var rv) && rv.ValueKind == JsonValueKind.Number)
                {
                    score = rv.GetInt32().ToString();
                }
                var genres = string.Empty;
                if (item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                {
                    genres = string.Join(", ", tags.EnumerateArray().Take(3).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                var poster = item.TryGetProperty("tiny_image", out var img) ? (img.GetString() ?? string.Empty) : string.Empty;
                var dto = new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = price,
                    Genre = genres,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = string.Empty,
                    Score = score,
                    Price = price,
                    Source = appId > 0 ? "steam" : string.Empty,
                    SourceId = appId > 0 ? appId.ToString() : string.Empty
                };

                if (appId > 0 && (string.IsNullOrWhiteSpace(dto.Genre) || string.IsNullOrWhiteSpace(dto.Summary) || string.IsNullOrWhiteSpace(dto.Price)))
                {
                    var detail = await GetSteamAppDetailAsync(client, appId, lang);
                    if (detail is not null)
                    {
                        if (string.IsNullOrWhiteSpace(dto.Genre)) dto.Genre = detail.Value.Genre;
                        if (string.IsNullOrWhiteSpace(dto.Summary)) dto.Summary = detail.Value.Summary;
                        if (string.IsNullOrWhiteSpace(dto.Price)) dto.Price = detail.Value.Price;
                        if (string.IsNullOrWhiteSpace(dto.PosterUrl)) dto.PosterUrl = detail.Value.Poster;
                    }
                }

                list.Add(dto);
            }

            if (list.Count == 0)
            {
                return await SearchSteamCommunityAppsAsync(query, lang);
            }

            var fallback = await SearchSteamCommunityAppsAsync(query, lang);
            var merged = list.Concat(fallback)
                .GroupBy(x => x.Name.Trim().ToLowerInvariant())
                .Select(g => g.First())
                .ToList();
            return RankFuzzy(query, merged);
        }
        catch
        {
            return await SearchSteamCommunityAppsAsync(query, lang);
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchImdbSuggestionsAsync(string query)
    {
        var q = (query ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(q))
        {
            return new List<CatalogSuggestionViewModel>();
        }

        var first = char.IsLetterOrDigit(q[0]) ? q[0] : 'a';
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://v2.sg.media-imdb.com/suggestion/{first}/{Uri.EscapeDataString(q)}.json";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("d", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in items.EnumerateArray().Take(20))
            {
                var type = item.TryGetProperty("qid", out var qid) ? (qid.GetString() ?? string.Empty) : string.Empty;
                if (!string.Equals(type, "movie", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(type, "feature", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var title = item.TryGetProperty("l", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var year = item.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32().ToString() : string.Empty;
                var poster = item.TryGetProperty("i", out var iObj) && iObj.TryGetProperty("imageUrl", out var iu)
                    ? (iu.GetString() ?? string.Empty)
                    : string.Empty;
                var imdbSuggestId = item.TryGetProperty("id", out var imdbIdEl) ? (imdbIdEl.GetString() ?? string.Empty) : string.Empty;

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = year,
                    Genre = string.Empty,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Summary = string.Empty,
                    Score = string.Empty,
                    Price = string.Empty,
                    ReleaseDate = year,
                    Year = year,
                    Source = imdbSuggestId.StartsWith("tt", StringComparison.Ordinal) ? "imdb" : string.Empty,
                    SourceId = imdbSuggestId
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchSteamCommunityAppsAsync(string query, string lang)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var en = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var url = $"https://steamcommunity.com/actions/SearchApps/{Uri.EscapeDataString(query)}";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return SearchLocalGames(query, lang);
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in doc.RootElement.EnumerateArray().Take(20))
            {
                var title = item.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var appId = item.TryGetProperty("appid", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                    ? idEl.GetInt32()
                    : 0;

                var dto = new CatalogSuggestionViewModel
                {
                    Name = title,
                    Genre = string.Empty,
                    PosterUrl = string.Empty,
                    Summary = string.Empty,
                    Score = string.Empty,
                    Price = string.Empty,
                    Source = appId > 0 ? "steam" : string.Empty,
                    SourceId = appId > 0 ? appId.ToString() : string.Empty
                };

                if (appId > 0)
                {
                    var detail = await GetSteamAppDetailAsync(client, appId, lang);
                    if (detail is not null)
                    {
                        dto.Genre = detail.Value.Genre;
                        dto.Summary = detail.Value.Summary;
                        dto.Price = string.IsNullOrWhiteSpace(detail.Value.Price) ? (en ? "Free" : "Ucretsiz") : detail.Value.Price;
                        dto.PosterUrl = detail.Value.Poster;
                    }
                }

                list.Add(dto);
            }

            var merged = list.Concat(SearchLocalGames(query, lang))
                .GroupBy(x => x.Name.Trim().ToLowerInvariant())
                .Select(g => g.First())
                .ToList();

            return RankFuzzy(query, merged);
        }
        catch
        {
            return SearchLocalGames(query, lang);
        }
    }

    internal static List<CatalogSuggestionViewModel> SearchLocalCartoons(string query, string lang)
    {
        var tr = !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var local = new List<CatalogSuggestionViewModel>
        {
            new() { Name = "SpongeBob SquarePants", AltName = "Sunger Bob", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Nickelodeon'un Bikini Bottom maceralari." : "Nickelodeon's Bikini Bottom adventures.", Score = "8.2", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/81/202627.jpg" },
            new() { Name = "Henry Danger", AltName = "Risk Avcisi Henry", Genre = tr ? "Aile, Komedi, Cocuk" : "Family, Comedy, Kids", Summary = tr ? "Nickelodeon dizisi, Kaptan Man'in yardimcisi Henry'nin maceralari." : "Nickelodeon series about Henry's adventures as Captain Man's sidekick.", Score = "5.1", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/1/2605.jpg" },
            new() { Name = "The Loud House", AltName = "Gurultu Ailesi", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Nickelodeon aile-komedi animasyonu." : "Nickelodeon family-comedy animation.", Score = "7.1", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/103/258851.jpg" },
            new() { Name = "Avatar: The Last Airbender", AltName = "Avatar Son Hava Bukucu", Genre = tr ? "Animasyon, Macera, Fantastik" : "Animation, Adventure, Fantasy", Summary = tr ? "Nickelodeon efsanesi." : "Nickelodeon classic.", Score = "9.3", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/1/2608.jpg" },
            new() { Name = "Teenage Mutant Ninja Turtles", AltName = "Ninja Kaplumbagalar", Genre = tr ? "Animasyon, Aksiyon" : "Animation, Action", Summary = tr ? "Nickelodeon TMNT serisi." : "Nickelodeon TMNT series.", Score = "7.8", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/2/6756.jpg" },
            new() { Name = "Adventure Time", AltName = "Macera Zamani", Genre = tr ? "Animasyon, Fantastik" : "Animation, Fantasy", Summary = tr ? "Cartoon Network klasiği." : "A Cartoon Network classic.", Score = "8.6", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/9/96/Adventure_Time_-_Title_card.png" },
            new() { Name = "Regular Show", AltName = "Sira Disi", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Cartoon Network komedi serisi." : "Cartoon Network comedy series.", Score = "8.5", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/6/16903.jpg" },
            new() { Name = "Ben 10", AltName = "Ben Ten", Genre = tr ? "Animasyon, Aksiyon, Macera" : "Animation, Action, Adventure", Summary = tr ? "Cartoon Network aksiyon-macera serisi." : "Cartoon Network action-adventure series.", Score = "7.5", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/75/188428.jpg" },
            new() { Name = "The Amazing World of Gumball", AltName = "Gumball", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Cartoon Network modern animasyon hit'i." : "Cartoon Network modern animation hit.", Score = "8.3", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/132/332541.jpg" },
            new() { Name = "We Bare Bears", AltName = "Uc Ayicik", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Cartoon Network sevimli ayiciklar serisi." : "Cartoon Network adorable bear series.", Score = "7.9", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/54/136717.jpg" },
            new() { Name = "Phineas and Ferb", AltName = "Fineas ve Forb", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Disney Television Animation yapimi." : "Disney Television Animation production.", Score = "8.1", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/89/223318.jpg" },
            new() { Name = "Gravity Falls", AltName = "Esrarengiz Kasaba", Genre = tr ? "Animasyon, Gizem, Komedi" : "Animation, Mystery, Comedy", Summary = tr ? "Disney Channel/Disney Television Animation efsanesi." : "Disney Channel/Disney Television Animation classic.", Score = "8.9", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/49/123761.jpg" },
            new() { Name = "DuckTales", AltName = "Varyemezler", Genre = tr ? "Animasyon, Macera, Komedi" : "Animation, Adventure, Comedy", Summary = tr ? "Disney Television Animation serisi." : "Disney Television Animation series.", Score = "8.2", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/113/282455.jpg" },
            new() { Name = "Kim Possible", Genre = tr ? "Animasyon, Aksiyon, Komedi" : "Animation, Action, Comedy", Summary = tr ? "Disney Channel animasyon klasigi." : "Disney Channel animation classic.", Score = "7.2", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/232/580356.jpg" },
            new() { Name = "The Owl House", AltName = "Baykus Evi", Genre = tr ? "Animasyon, Fantastik" : "Animation, Fantasy", Summary = tr ? "Disney Television Animation modern serisi." : "Disney Television Animation modern series.", Score = "8.5", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/238/596972.jpg" },
            new() { Name = "Amphibia", Genre = tr ? "Animasyon, Fantastik, Macera" : "Animation, Fantasy, Adventure", Summary = tr ? "Disney Television Animation." : "Disney Television Animation.", Score = "8.0", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/225/564634.jpg" },
            new() { Name = "Frozen", AltName = "Karlar Ulkesi", Genre = tr ? "Animasyon, Muzikal" : "Animation, Musical", Summary = tr ? "Disney prensesleri Elsa ve Anna'nin hikayesi." : "Disney princess story of Elsa and Anna.", Score = "7.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/0/05/Frozen_%282013_film%29_poster.jpg" },
            new() { Name = "Moana", AltName = "Vaiana", Genre = tr ? "Animasyon, Macera" : "Animation, Adventure", Summary = tr ? "Disney animasyon filmi." : "Disney animated feature.", Score = "7.6", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/2/26/Moana_Teaser_Poster.jpg" },
            new() { Name = "Encanto", Genre = tr ? "Animasyon, Muzikal" : "Animation, Musical", Summary = tr ? "Disney aile temali animasyon filmi." : "Disney family-themed animated feature.", Score = "7.2", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/1/1d/Encanto_poster.jpeg" },
            new() { Name = "Zootopia", AltName = "Zootropolis", Genre = tr ? "Animasyon, Komedi, Macera" : "Animation, Comedy, Adventure", Summary = tr ? "Disney polisiye-komedi animasyonu." : "Disney buddy-cop animation.", Score = "8.0", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/9/96/Zootopia_%28movie_poster%29.jpg" },
            new() { Name = "Tangled", AltName = "Rapunzel", Genre = tr ? "Animasyon, Macera, Komedi" : "Animation, Adventure, Comedy", Summary = tr ? "Disney prenses animasyonu." : "Disney princess animation.", Score = "7.7", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/a/a8/Tangled_poster.jpg" },
            new() { Name = "Bolt", Genre = tr ? "Animasyon, Aile" : "Animation, Family", Summary = tr ? "Disney'in Bolt animasyon filmi." : "Disney's Bolt animated film.", Score = "6.8", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/4/44/Bolt_poster.jpg" },
            new() { Name = "Toy Story", AltName = "Oyuncak Hikayesi", Genre = tr ? "Animasyon, Aile" : "Animation, Family", Summary = tr ? "Pixar'in oyuncaklar dunyasi." : "Pixar's world of toys.", Score = "8.3", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/1/13/Toy_Story.jpg" },
            new() { Name = "Cars", AltName = "Arabalar", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Pixar'in yaris dunyasi." : "Pixar racing world.", Score = "7.2", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/3/34/Cars_2006.jpg" },
            new() { Name = "Coco", Genre = tr ? "Animasyon, Aile, Muzik" : "Animation, Family, Music", Summary = tr ? "Pixar'in muzik ve aile temali filmi." : "Pixar's music and family themed film.", Score = "8.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/9/90/Coco_%282017_film%29_poster.jpg" },
            new() { Name = "Inside Out", AltName = "Ters Yuz", Genre = tr ? "Animasyon, Aile, Komedi" : "Animation, Family, Comedy", Summary = tr ? "Pixar'in duygular dunyasi." : "Pixar's world of emotions.", Score = "8.1", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/f/f7/Inside_Out_%282015_film%29_poster.jpg" },
            new() { Name = "Finding Nemo", AltName = "Kayıp Balik Nemo", Genre = tr ? "Animasyon, Macera" : "Animation, Adventure", Summary = tr ? "Pixar deniz macerasi." : "Pixar sea adventure.", Score = "8.2", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/2/29/Finding_Nemo.jpg" },
            new() { Name = "WALL-E", Genre = tr ? "Animasyon, Bilim Kurgu" : "Animation, Sci-Fi", Summary = tr ? "Pixar'in robot hikayesi." : "Pixar robot story.", Score = "8.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/c/c2/WALL-Eposter.jpg" },
            new() { Name = "Up", AltName = "Yukari Bak", Genre = tr ? "Animasyon, Macera" : "Animation, Adventure", Summary = tr ? "Pixar klasik macera filmi." : "Pixar classic adventure film.", Score = "8.3", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/0/05/Up_%282009_film%29.jpg" },
            new() { Name = "Shrek", AltName = "Srek", Genre = tr ? "Animasyon, Komedi, Macera" : "Animation, Comedy, Adventure", Summary = tr ? "DreamWorks klasik animasyon serisi." : "DreamWorks classic animated franchise.", Score = "7.9", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/3/39/Shrek.jpg" },
            new() { Name = "Puss in Boots", AltName = "Cizmeli Kedi", Genre = tr ? "Animasyon, Macera" : "Animation, Adventure", Summary = tr ? "DreamWorks'un Cizmeli Kedi macerasi." : "DreamWorks' Puss in Boots adventure.", Score = "7.0", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/6/6d/Puss_in_Boots_2011_poster.jpg" },
            new() { Name = "Kung Fu Panda", Genre = tr ? "Animasyon, Aksiyon" : "Animation, Action", Summary = tr ? "DreamWorks'ten Po'nun efsane yolculugu." : "Po's legendary journey from DreamWorks.", Score = "7.6", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/7/76/Kungfupanda.jpg" },
            new() { Name = "How to Train Your Dragon", AltName = "Ejderhani Nasil Egitirsin", Genre = tr ? "Animasyon, Fantastik, Macera" : "Animation, Fantasy, Adventure", Summary = tr ? "DreamWorks ejderha serisi." : "DreamWorks dragon series.", Score = "8.1", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/9/99/How_to_Train_Your_Dragon_Poster.jpg" },
            new() { Name = "Madagascar", Genre = tr ? "Animasyon, Komedi, Macera" : "Animation, Comedy, Adventure", Summary = tr ? "DreamWorks hayvanat bahcesi macerasi." : "DreamWorks zoo adventure.", Score = "6.9", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/6/60/Madagascar_%282005_film%29.jpg" },
            new() { Name = "Trolls", Genre = tr ? "Animasyon, Muzikal, Komedi" : "Animation, Musical, Comedy", Summary = tr ? "DreamWorks muzikli animasyon serisi." : "DreamWorks musical animation franchise.", Score = "6.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/a/a0/Trolls_%28film%29_poster.jpg" },
            new() { Name = "The Boss Baby", AltName = "Patron Bebek", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "DreamWorks komedi filmi." : "DreamWorks comedy film.", Score = "6.3", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/0/0e/The_Boss_Baby_poster.jpg" },
            new() { Name = "Spider-Man: Into the Spider-Verse", AltName = "Spider Verse", Genre = tr ? "Animasyon, Aksiyon" : "Animation, Action", Summary = tr ? "Sony Pictures Animation yapimi Oscarli film." : "Sony Pictures Animation Oscar-winning film.", Score = "8.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/f/fb/Spider-Man_Into_the_Spider-Verse_poster.jpg" },
            new() { Name = "Hotel Transylvania", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Sony Pictures Animation canavar komedisi." : "Sony Pictures Animation monster comedy.", Score = "7.0", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/2/20/Hotel_Transylvania_Poster.jpg" },
            new() { Name = "Cloudy with a Chance of Meatballs", AltName = "Kofte Yagmuru", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Sony Pictures Animation komedisi." : "Sony Pictures Animation comedy.", Score = "6.9", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/0/01/Cloudy_with_a_Chance_of_Meatballs_poster.jpg" },
            new() { Name = "The Smurfs", AltName = "Sirinler", Genre = tr ? "Animasyon, Aile, Komedi" : "Animation, Family, Comedy", Summary = tr ? "Sony yapimi Sirinler filmi." : "Sony produced Smurfs film.", Score = "5.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/3/35/The_Smurfs_poster.jpg" },
            new() { Name = "Despicable Me", AltName = "Cilgin Hirsiz", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Illumination'in Minion evreni." : "Illumination's Minion universe.", Score = "7.6", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/d/db/Despicable_Me_Poster.jpg" },
            new() { Name = "Minions", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Illumination Minions filmi." : "Illumination Minions film.", Score = "6.4", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/3/3d/Minions_poster.jpg" },
            new() { Name = "Sing", Genre = tr ? "Animasyon, Muzikal, Komedi" : "Animation, Musical, Comedy", Summary = tr ? "Illumination muzik yarismasi filmi." : "Illumination singing contest film.", Score = "7.1", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/8/8f/Sing_%282016_animated_film%29_poster.jpg" },
            new() { Name = "The Secret Life of Pets", AltName = "Evcil Hayvanlarin Gizli Yasami", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Illumination evcil hayvan komedisi." : "Illumination pet comedy.", Score = "6.5", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/6/64/The_Secret_Life_of_Pets_poster.jpg" },
            new() { Name = "The Super Mario Bros. Movie", AltName = "Super Mario Bros Filmi", Genre = tr ? "Animasyon, Macera, Komedi" : "Animation, Adventure, Comedy", Summary = tr ? "Illumination ve Nintendo ortak yapimi." : "Illumination and Nintendo co-production.", Score = "7.1", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/4/44/The_Super_Mario_Bros._Movie_poster.jpg" },
            new() { Name = "PAW Patrol: The Movie", AltName = "Pati Devriyesi", Genre = tr ? "Animasyon, Aile" : "Animation, Family", Summary = tr ? "Paramount/Nickelodeon animasyon filmi." : "Paramount/Nickelodeon animated movie.", Score = "6.1", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/0/0f/PAW_Patrol_The_Movie_poster.jpg" },
            new() { Name = "Teenage Mutant Ninja Turtles: Mutant Mayhem", AltName = "Mutant Kargasasi", Genre = tr ? "Animasyon, Aksiyon" : "Animation, Action", Summary = tr ? "Paramount Animation yapimi TMNT filmi." : "TMNT animated feature by Paramount Animation.", Score = "7.2", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/7/75/Teenage_Mutant_Ninja_Turtles_Mutant_Mayhem_poster.jpg" },
            new() { Name = "Looney Tunes", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Warner Bros. Animation klasigi." : "Warner Bros. Animation classic.", Score = "7.5", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/7/75/Looney_Tunes_golden_collection.jpg" },
            new() { Name = "Tom and Jerry", Genre = tr ? "Animasyon, Komedi" : "Animation, Comedy", Summary = tr ? "Warner Bros. Animation klasik serisi." : "Warner Bros. Animation classic series.", Score = "8.0", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/f/f6/TomandJerryTitleCardc.jpg" },
            new() { Name = "Scooby-Doo", Genre = tr ? "Animasyon, Gizem" : "Animation, Mystery", Summary = tr ? "Scooby ve ekibi gizemleri cozer." : "Scooby and team solve mysteries.", Score = "7.6", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/5/53/Scooby-Doo%21_Mystery_Incorporated_title_card.png" },
            new() { Name = "Teen Titans Go!", AltName = "Genc Titanlar", Genre = tr ? "Animasyon, Komedi, Aksiyon" : "Animation, Comedy, Action", Summary = tr ? "Cartoon Network/Warner ortak evreni." : "Cartoon Network/Warner shared universe.", Score = "5.7", PosterUrl = "https://static.tvmaze.com/uploads/images/medium_portrait/43/109351.jpg" }
        };
        return RankFuzzy(query, local);
    }

    internal static List<CatalogSuggestionViewModel> SearchLocalMovies(string query)
    {
        var local = new List<CatalogSuggestionViewModel>
        {
            new() { Name = "The Godfather", Genre = "Crime, Drama", Summary = "The aging patriarch of an organized crime dynasty transfers control to his reluctant son.", Score = "9.2", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/1/1c/Godfather_ver1.jpg" },
            new() { Name = "Interstellar", Genre = "Adventure, Drama, Sci-Fi", Summary = "A team of explorers travel through a wormhole in space.", Score = "8.7", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/b/bc/Interstellar_film_poster.jpg" },
            new() { Name = "The Dark Knight", Genre = "Action, Crime, Drama", Summary = "Batman faces the Joker in Gotham.", Score = "9.0", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/8/8a/Dark_Knight.jpg" },
            new() { Name = "Inception", Genre = "Action, Sci-Fi, Thriller", Summary = "A thief steals information by infiltrating dreams.", Score = "8.8", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/7/7f/Inception_ver3.jpg" }
        };
        return RankFuzzy(query, local);
    }

    internal static List<CatalogSuggestionViewModel> SearchLocalGames(string query, string lang)
    {
        var tr = !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var local = new List<CatalogSuggestionViewModel>
        {
            new() { Name = "Zula", Genre = tr ? "Aksiyon, Nisanci" : "Action, Shooter", Summary = tr ? "Turk yapimi rekabetci FPS oyunu." : "A competitive FPS game.", Price = tr ? "Ucretsiz" : "Free", PosterUrl = "https://cdn.cloudflare.steamstatic.com/steam/apps/513710/header.jpg" },
            new() { Name = "Apex Legends", Genre = tr ? "Aksiyon, Battle Royale" : "Action, Battle Royale", Summary = tr ? "Takim tabanli battle royale nişanci oyunu." : "Squad-based battle royale shooter.", Price = tr ? "Ucretsiz" : "Free", PosterUrl = "https://cdn.cloudflare.steamstatic.com/steam/apps/1172470/header.jpg" }
        };
        return RankFuzzy(query, local);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchComicsAsync(string query, string lang)
    {
        var google = await SearchGoogleBooksAsync($"{query} comic graphic novel dc marvel", comicsOnly: true, lang);
        var open = await SearchOpenLibraryAsync($"{query} comic", lang);
        var local = new List<CatalogSuggestionViewModel>
        {
            new() { Name = "Batman: Year One", Genre = "Comic, Superhero", Summary = "Bruce Wayne'in Batman olarak ilk donemi.", PosterUrl = "https://covers.openlibrary.org/b/isbn/9781401207526-M.jpg", Score = string.Empty },
            new() { Name = "The Killing Joke", Genre = "Comic, Superhero", Summary = "Batman ve Joker'in karanlik hikayesi.", PosterUrl = "https://covers.openlibrary.org/b/isbn/9781401216672-M.jpg", Score = string.Empty }
        };

        var merged = google.Concat(open).Concat(local)
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .ToList();
        return RankFuzzy(query, merged);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchWebtoonAsync(string query, string lang)
    {
        var anilist = await SearchAniListWebtoonAsync(query);
        var mangadex = await SearchMangaDexWebtoonAsync(query);
        var kitsu = await SearchKitsuMangaAsync(query);
        var jikan = await SearchJikanAsync(query, anime: false);
        var google = (anilist.Count + mangadex.Count + kitsu.Count + jikan.Count) < 8
            ? await SearchGoogleBooksAsync($"{query} webtoon manhwa webcomic", true, lang)
            : new List<CatalogSuggestionViewModel>();
        var local = SearchLocalWebtoons(query, lang);

        var merged = anilist.Concat(mangadex).Concat(kitsu).Concat(jikan).Concat(google).Concat(local)
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .ToList();
        return RankFuzzy(query, merged);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchAniListWebtoonAsync(string query)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);

        var graphQl = """
            query ($search: String) {
              Page(page: 1, perPage: 24) {
                media(search: $search, type: MANGA, sort: SEARCH_MATCH) {
                  id
                  idMal
                  title { romaji english native }
                  description(asHtml: false)
                  coverImage { large medium }
                  genres
                  averageScore
                  format
                  countryOfOrigin
                }
              }
            }
            """;

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                query = graphQl,
                variables = new { search = query }
            });

            using var response = await client.PostAsync(
                "https://graphql.anilist.co",
                new StringContent(payload, Encoding.UTF8, "application/json"));

            if (!response.IsSuccessStatusCode)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("Page", out var page) ||
                !page.TryGetProperty("media", out var media) ||
                media.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var item in media.EnumerateArray())
            {
                var title = string.Empty;
                var altTitle = string.Empty;
                if (item.TryGetProperty("title", out var titleObj))
                {
                    title = FirstNonEmpty(
                        titleObj.TryGetProperty("english", out var en) ? en.GetString() : null,
                        titleObj.TryGetProperty("romaji", out var ro) ? ro.GetString() : null,
                        titleObj.TryGetProperty("native", out var na) ? na.GetString() : null);
                    altTitle = FirstNonEmpty(
                        titleObj.TryGetProperty("romaji", out var roAlt) ? roAlt.GetString() : null,
                        titleObj.TryGetProperty("native", out var naAlt) ? naAlt.GetString() : null);
                }

                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var genres = item.TryGetProperty("genres", out var gs) && gs.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", gs.EnumerateArray().Take(4).Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
                    : string.Empty;
                var score = item.TryGetProperty("averageScore", out var sc) && sc.ValueKind == JsonValueKind.Number
                    ? (sc.GetInt32() / 10.0).ToString("0.0")
                    : string.Empty;
                var summary = item.TryGetProperty("description", out var desc) ? StripHtml(desc.GetString() ?? string.Empty) : string.Empty;
                var poster = string.Empty;
                if (item.TryGetProperty("coverImage", out var cover))
                {
                    poster = FirstNonEmpty(
                        cover.TryGetProperty("large", out var large) ? large.GetString() : null,
                        cover.TryGetProperty("medium", out var medium) ? medium.GetString() : null);
                }

                var aniId = item.TryGetProperty("id", out var aniIdEl) && aniIdEl.ValueKind == JsonValueKind.Number
                    ? aniIdEl.GetInt32().ToString()
                    : string.Empty;
                var aniExternal = new Dictionary<string, string>();
                if (item.TryGetProperty("idMal", out var aniMalEl) && aniMalEl.ValueKind == JsonValueKind.Number)
                {
                    aniExternal["mal_manga"] = aniMalEl.GetInt32().ToString();
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = altTitle,
                    Genre = string.IsNullOrWhiteSpace(genres) ? "Webtoon" : $"Webtoon, {genres}",
                    Summary = summary,
                    Score = score,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty,
                    Source = string.IsNullOrWhiteSpace(aniId) ? string.Empty : "anilist",
                    SourceId = aniId,
                    ExternalIds = aniExternal
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchMangaDexWebtoonAsync(string query)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url =
            $"https://api.mangadex.org/manga?title={Uri.EscapeDataString(query)}&limit=24&includes[]=cover_art&contentRating[]=safe&contentRating[]=suggestive&order[relevance]=desc";

        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var row in data.EnumerateArray())
            {
                var id = row.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(id) || !row.TryGetProperty("attributes", out var at))
                {
                    continue;
                }

                var title = at.TryGetProperty("title", out var titles) ? PickLocalizedString(titles) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var altName = string.Empty;
                if (at.TryGetProperty("altTitles", out var altTitles) && altTitles.ValueKind == JsonValueKind.Array)
                {
                    altName = altTitles.EnumerateArray()
                        .Select(PickLocalizedString)
                        .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && !string.Equals(x, title, StringComparison.OrdinalIgnoreCase))
                        ?? string.Empty;
                }

                var summary = at.TryGetProperty("description", out var descriptions) ? PickLocalizedString(descriptions) : string.Empty;
                var genres = new List<string>();
                if (at.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tag in tags.EnumerateArray())
                    {
                        if (tag.TryGetProperty("attributes", out var tagAttr) &&
                            tagAttr.TryGetProperty("group", out var group) &&
                            string.Equals(group.GetString(), "genre", StringComparison.OrdinalIgnoreCase) &&
                            tagAttr.TryGetProperty("name", out var tagNames))
                        {
                            var tagName = PickLocalizedString(tagNames);
                            if (!string.IsNullOrWhiteSpace(tagName))
                            {
                                genres.Add(tagName);
                            }
                        }
                    }
                }

                var coverFile = string.Empty;
                if (row.TryGetProperty("relationships", out var rels) && rels.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rel in rels.EnumerateArray())
                    {
                        if (rel.TryGetProperty("type", out var typeEl) &&
                            string.Equals(typeEl.GetString(), "cover_art", StringComparison.OrdinalIgnoreCase) &&
                            rel.TryGetProperty("attributes", out var relAttr) &&
                            relAttr.TryGetProperty("fileName", out var fileEl))
                        {
                            coverFile = fileEl.GetString() ?? string.Empty;
                            break;
                        }
                    }
                }

                var poster = string.IsNullOrWhiteSpace(coverFile)
                    ? string.Empty
                    : $"https://uploads.mangadex.org/covers/{id}/{coverFile}.256.jpg";

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    AltName = altName,
                    Genre = genres.Count == 0 ? "Webtoon" : $"Webtoon, {string.Join(", ", genres.Take(4))}",
                    Summary = summary,
                    PosterUrl = poster,
                    Source = "mangadex",
                    SourceId = id
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal static string PickLocalizedString(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        foreach (var key in new[] { "en", "tr", "ja-ro", "ko-ro", "ko", "ja" })
        {
            if (obj.TryGetProperty(key, out var value))
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        foreach (var prop in obj.EnumerateObject())
        {
            var text = prop.Value.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return string.Empty;
    }

    internal static List<CatalogSuggestionViewModel> SearchLocalWebtoons(string query, string lang)
    {
        var tr = !string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var local = new List<CatalogSuggestionViewModel>
        {
            new() { Name = "Solo Leveling", Genre = tr ? "Webtoon, Aksiyon, Fantastik" : "Webtoon, Action, Fantasy", Summary = tr ? "Zayif bir avcinin guclenme hikayesi." : "A weak hunter rises into a legendary power.", Score = "8.8", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/9/99/Solo_Leveling_Webtoon.png" },
            new() { Name = "Tower of God", Genre = tr ? "Webtoon, Macera, Fantastik" : "Webtoon, Adventure, Fantasy", Summary = tr ? "Kulenin zirvesine cikmak isteyenlerin hikayesi." : "Climbers risk everything to reach the top of the Tower.", Score = "8.5", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/thumb/7/7e/Tower_of_God_%28manhwa%29.jpg/330px-Tower_of_God_%28manhwa%29.jpg" },
            new() { Name = "The God of High School", Genre = tr ? "Webtoon, Aksiyon" : "Webtoon, Action", Summary = tr ? "Turnuvada mucadele eden genc dovusculer." : "Young fighters clash in a supernatural martial arts tournament.", Score = "7.9", PosterUrl = "https://upload.wikimedia.org/wikipedia/en/3/35/The_God_of_High_School.jpg" },
            new() { Name = "Lore Olympus", Genre = tr ? "Webtoon, Romantik, Fantastik" : "Webtoon, Romance, Fantasy", Summary = tr ? "Yunan mitolojisini modern bir romantik dram olarak anlatir." : "Greek myth retold as a modern romantic drama.", Score = "8.4" },
            new() { Name = "True Beauty", Genre = tr ? "Webtoon, Romantik, Dram" : "Webtoon, Romance, Drama", Summary = tr ? "Makyajla yeni bir hayat kuran bir gencin ask ve kimlik hikayesi." : "A teen navigates love, image, and identity after a glow-up.", Score = "8.0" },
            new() { Name = "Omniscient Reader", Genre = tr ? "Webtoon, Aksiyon, Fantastik" : "Webtoon, Action, Fantasy", Summary = tr ? "Sadece kendisinin bildigi bir roman gercege donusur." : "A web novel becomes reality for its sole complete reader.", Score = "8.7" },
            new() { Name = "Lookism", Genre = tr ? "Webtoon, Aksiyon, Dram" : "Webtoon, Action, Drama", Summary = tr ? "Iki bedene sahip olan bir genc okul ve toplum baskisiyla yuzlesir." : "A bullied teen wakes up with a second, ideal body.", Score = "8.2" },
            new() { Name = "Noblesse", Genre = tr ? "Webtoon, Aksiyon, Dogauustu" : "Webtoon, Action, Supernatural", Summary = tr ? "Asil bir vampir modern dunyada uyanir ve dostlarini korur." : "An ancient noble awakens and protects his new friends.", Score = "8.1" },
            new() { Name = "Sweet Home", Genre = tr ? "Webtoon, Korku, Gerilim" : "Webtoon, Horror, Thriller", Summary = tr ? "Canavara donusen insanlarin arasinda hayatta kalma mucadelesi." : "Residents fight to survive as people turn into monsters.", Score = "8.3" },
            new() { Name = "Bastard", Genre = tr ? "Webtoon, Gerilim, Dram" : "Webtoon, Thriller, Drama", Summary = tr ? "Bir genc, seri katil babasinin golgesinden kurtulmaya calisir." : "A boy tries to escape the shadow of his serial killer father.", Score = "8.4" },
            new() { Name = "Eleceed", Genre = tr ? "Webtoon, Aksiyon, Komedi" : "Webtoon, Action, Comedy", Summary = tr ? "Hizli bir genc ve guclu bir akil hocasi beraber buyur." : "A kind speedster and a powerful mentor grow together.", Score = "8.6" },
            new() { Name = "The Boxer", Genre = tr ? "Webtoon, Spor, Dram" : "Webtoon, Sports, Drama", Summary = tr ? "Duygusuz bir dahi boks dunyasinda yukselir." : "An emotionless prodigy rises through the boxing world.", Score = "8.5" },
            new() { Name = "unOrdinary", Genre = tr ? "Webtoon, Aksiyon, Okul" : "Webtoon, Action, School", Summary = tr ? "Guclerin statuyu belirledigi okulda gizemli bir ogrenci dengeleri bozar." : "A student disrupts a school ruled by superpower hierarchy.", Score = "7.8" },
            new() { Name = "I Love Yoo", Genre = tr ? "Webtoon, Romantik, Dram" : "Webtoon, Romance, Drama", Summary = tr ? "Ask, aile ve guven sorunlariyla buyuyen bir hikaye." : "A drama about love, family, and trust.", Score = "7.9" },
            new() { Name = "Weak Hero", Genre = tr ? "Webtoon, Aksiyon, Okul" : "Webtoon, Action, School", Summary = tr ? "Zeki ama fiziksel olarak zayif bir ogrenci zorbalara karsi savasir." : "A sharp but physically weak student fights bullies.", Score = "8.2" },
            new() { Name = "Wind Breaker", Genre = tr ? "Webtoon, Spor, Dram" : "Webtoon, Sports, Drama", Summary = tr ? "Bisiklet tutkusu, rekabet ve arkadaslik hikayesi." : "A cycling story about rivalry, ambition, and friendship.", Score = "8.1" },
            new() { Name = "Viral Hit", Genre = tr ? "Webtoon, Aksiyon, Komedi" : "Webtoon, Action, Comedy", Summary = tr ? "Zayif bir genc dovus videolariyla viral olur." : "A weak teen goes viral by learning how to fight.", Score = "8.0" },
            new() { Name = "The Remarried Empress", Genre = tr ? "Webtoon, Romantik, Fantastik" : "Webtoon, Romance, Fantasy", Summary = tr ? "Bir imparatorice ihanetin ardindan kaderini yeniden yazar." : "An empress rewrites her future after betrayal.", Score = "8.2" },
            new() { Name = "Doom Breaker", Genre = tr ? "Webtoon, Aksiyon, Fantastik" : "Webtoon, Action, Fantasy", Summary = tr ? "Bir savasci tanrilara karsi ikinci sansini kullanir." : "A warrior receives a second chance to defy the gods.", Score = "8.3" },
            new() { Name = "Return of the Blossoming Blade", Genre = tr ? "Webtoon, Aksiyon, Murim" : "Webtoon, Action, Murim", Summary = tr ? "Efsanevi bir kilic ustasi tarikatini yeniden ayaga kaldirir." : "A legendary swordsman returns to rebuild his sect.", Score = "8.6" },
            new() { Name = "Teenage Mercenary", Genre = tr ? "Webtoon, Aksiyon, Dram" : "Webtoon, Action, Drama", Summary = tr ? "Eski bir cocuk asker lise hayatina uyum saglamaya calisir." : "A former child soldier tries to live as a high school student.", Score = "8.1" },
            new() { Name = "The World After the Fall", Genre = tr ? "Webtoon, Aksiyon, Fantastik" : "Webtoon, Action, Fantasy", Summary = tr ? "Dunyanin cokusunden sonra gercegin pesine dusen bir savasci." : "A fighter searches for truth after the world collapses.", Score = "8.0" },
            new() { Name = "Hero Killer", Genre = tr ? "Webtoon, Aksiyon, Intikam" : "Webtoon, Action, Revenge", Summary = tr ? "Bir kadin kahraman sistemine karsi intikam pesine duser." : "A woman seeks revenge against a corrupt hero system.", Score = "8.0" },
            new() { Name = "Purple Hyacinth", Genre = tr ? "Webtoon, Gizem, Dram" : "Webtoon, Mystery, Drama", Summary = tr ? "Yalanlari anlayan bir dedektif ve bir suikastci birlikte calisir." : "A lie-detecting detective works with an assassin.", Score = "8.4" },
            new() { Name = "Castle Swimmer", Genre = tr ? "Webtoon, Fantastik, Romantik" : "Webtoon, Fantasy, Romance", Summary = tr ? "Deniz kralliklari ve kehanetlerle orulu bir fantastik hikaye." : "A fantasy story of sea kingdoms and prophecies.", Score = "8.0" },
            new() { Name = "SubZero", Genre = tr ? "Webtoon, Romantik, Fantastik" : "Webtoon, Romance, Fantasy", Summary = tr ? "Ejderha soyundan gelen iki krallik arasinda politik bir evlilik." : "A political marriage between heirs of dragon bloodlines.", Score = "7.8" },
            new() { Name = "Down To Earth", Genre = tr ? "Webtoon, Romantik, Komedi" : "Webtoon, Romance, Comedy", Summary = tr ? "Dunyaya dusen bir uzayli ve yalniz bir gencin hikayesi." : "An alien lands in the life of a lonely young man.", Score = "7.7" }
        };

        return RankFuzzy(query, local);
    }

    internal async Task<List<CatalogSuggestionViewModel>> SearchKitsuMangaAsync(string query)
    {
        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        var url = $"https://kitsu.io/api/edge/manga?filter[text]={Uri.EscapeDataString(query)}&page[limit]=20";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new List<CatalogSuggestionViewModel>();
            }

            var list = new List<CatalogSuggestionViewModel>();
            foreach (var row in items.EnumerateArray())
            {
                if (!row.TryGetProperty("attributes", out var at))
                {
                    continue;
                }

                var title = at.TryGetProperty("canonicalTitle", out var ct) ? (ct.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var synopsis = at.TryGetProperty("synopsis", out var sy) ? (sy.GetString() ?? string.Empty) : string.Empty;
                var subtype = at.TryGetProperty("subtype", out var st) ? (st.GetString() ?? string.Empty) : string.Empty;
                var score = at.TryGetProperty("averageRating", out var ar) ? (ar.GetString() ?? string.Empty) : string.Empty;
                var poster = string.Empty;
                if (at.TryGetProperty("posterImage", out var pi) && pi.TryGetProperty("small", out var small))
                {
                    poster = small.GetString() ?? string.Empty;
                }

                list.Add(new CatalogSuggestionViewModel
                {
                    Name = title,
                    Genre = string.IsNullOrWhiteSpace(subtype) ? "Webtoon" : $"Webtoon, {subtype}",
                    Summary = synopsis,
                    Score = score,
                    PosterUrl = NormalizePosterUrl(poster) ?? string.Empty
                });
            }

            return RankFuzzy(query, list);
        }
        catch
        {
            return new List<CatalogSuggestionViewModel>();
        }
    }

    internal async Task<List<CatalogSuggestionViewModel>> LocalizeCatalogItemsAsync(List<CatalogSuggestionViewModel> items, string lang)
    {
        if (items.Count == 0)
        {
            return items;
        }

        foreach (var item in items.Take(8))
        {
            item.Genre = await _translator.TranslateIfNeededAsync(item.Genre, lang);
            item.Summary = await _translator.TranslateIfNeededAsync(item.Summary, lang);
        }

        return items;
    }

    internal static async Task<(string Genre, string Summary, string Price, string Poster)?> GetSteamAppDetailAsync(HttpClient client, int appId, string lang)
    {
        var en = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var storeLang = en ? "english" : "turkish";
        var cc = en ? "us" : "tr";
        var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l={storeLang}&cc={cc}";
        try
        {
            await using var stream = await client.GetStreamAsync(url);
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty(appId.ToString(), out var appNode) ||
                !appNode.TryGetProperty("success", out var success) ||
                success.ValueKind != JsonValueKind.True ||
                !appNode.TryGetProperty("data", out var data))
            {
                return null;
            }

            var genre = string.Empty;
            if (data.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
            {
                genre = string.Join(", ",
                    genres.EnumerateArray()
                        .Take(3)
                        .Select(x => x.TryGetProperty("description", out var d) ? d.GetString() : null)
                        .Where(x => !string.IsNullOrWhiteSpace(x)));
            }

            var summary = data.TryGetProperty("short_description", out var sd) ? (sd.GetString() ?? string.Empty) : string.Empty;
            var price = string.Empty;
            if (data.TryGetProperty("price_overview", out var po) &&
                po.TryGetProperty("final_formatted", out var ff))
            {
                price = ff.GetString() ?? string.Empty;
            }

            var poster = data.TryGetProperty("header_image", out var hi) ? (hi.GetString() ?? string.Empty) : string.Empty;
            return (genre, summary, price, NormalizePosterUrl(poster) ?? string.Empty);
        }
        catch
        {
            return null;
        }
    }

    internal static double Similarity(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return 0;
        }

        var dist = LevenshteinDistance(a, b);
        var maxLen = Math.Max(a.Length, b.Length);
        return maxLen == 0 ? 1 : 1 - (double)dist / maxLen;
    }

    internal static bool IsAcceptableMatch(string input, string candidate)
    {
        static string N(string v) =>
            new((v ?? string.Empty)
                .Trim()
                .ToLowerInvariant()
                .Where(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
                .ToArray());

        var a = N(input);
        var b = N(candidate);
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        if (a == b)
        {
            return true;
        }

        if (b.Contains(a, StringComparison.Ordinal) || a.Contains(b, StringComparison.Ordinal))
        {
            return true;
        }

        return Similarity(a, b) >= 0.45;
    }

    internal static int LevenshteinDistance(string s, string t)
    {
        var n = s.Length;
        var m = t.Length;
        var d = new int[n + 1, m + 1];

        for (var i = 0; i <= n; i++)
        {
            d[i, 0] = i;
        }

        for (var j = 0; j <= m; j++)
        {
            d[0, j] = j;
        }

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = s[i - 1] == t[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);
            }
        }

        return d[n, m];
    }

    internal static string StripHtml(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        return Regex.Replace(input, "<.*?>", string.Empty).Trim();
    }
}
