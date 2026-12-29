using System.Diagnostics;
using System.Security.Claims;
using KategoriSecici.Data;
using KategoriSecici.Models;
using KategoriSecici.Services;
using KategoriSecici.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Controllers;

public class HomeController : Controller
{
    private readonly ILogger<HomeController> _logger;
    private readonly AppDbContext _dbContext;
    private readonly CatalogService _catalog;
    private readonly LiveCatalogService _live;
    private readonly TranslationService _translator;
    private readonly HomeFeedService _feed;

    public HomeController(
        ILogger<HomeController> logger,
        AppDbContext dbContext,
        CatalogService catalog,
        LiveCatalogService live,
        TranslationService translator,
        HomeFeedService feed)
    {
        _feed = feed;
        _logger = logger;
        _dbContext = dbContext;
        _catalog = catalog;
        _live = live;
        _translator = translator;
    }

    [HttpGet]
    public async Task<IActionResult> Anasayfa(string lang = "tr")
    {
        var currentLang = NormalizeLang(lang);
        ViewData["Lang"] = currentLang;
        ViewData["SelectedCategory"] = MedyaKategori.Film.ToString();
        ViewData["BodyClass"] = "anasayfa-page";
        ViewData["FullWidth"] = true;

        var model = new HomePageViewModel
        {
            Lang = currentLang,
            IsAuthenticated = User.Identity?.IsAuthenticated == true,
            Hero = await _feed.GetHeroAsync(currentLang),
            Popular = await _feed.GetFreshAndPopularAsync(currentLang),
            NewGames = await _feed.GetNewGamesAsync(currentLang)
        };

        var userId = GetCurrentUserId();
        if (userId is not null)
        {
            var personal = await _feed.GetPersonalAsync(userId.Value, currentLang);
            model.ForYou = personal.ForYou;
            model.BecauseRows = personal.BecauseRows;
            model.HasRatings = personal.HasRatings;
            model.InListIds = (await _dbContext.MedyaOgeleri.AsNoTracking()
                    .Where(x => x.AppUserId == userId.Value && x.CatalogItemId != null)
                    .Select(x => x.CatalogItemId!.Value)
                    .ToListAsync())
                .ToHashSet();
            // MUK / Cok Iyi puanladiklarina benzer: her yenilemede baska kategori ve eserler
            model.BecauseRows = (await _feed.GetTasteRowsAsync(userId.Value, currentLang))
                .Select(r => r with { Items = r.Items.Where(x => !model.InListIds.Contains(x.Id)).ToList() })
                .Where(r => r.Items.Count >= 4)
                .ToList();
        }

        return View(model);
    }

    /// <summary>Anasayfadaki "+" butonu: katalogdaki eseri tek tikla listeye ekler (JSON).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    [EnableRateLimiting("social")]
    public async Task<IActionResult> HizliEkle(long catalogId, string lang = "tr")
    {
        lang = NormalizeLang(lang);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return Unauthorized();
        }

        var item = await _catalog.GetAsync(catalogId);
        if (item is null)
        {
            return NotFound(new { message = lang == "en" ? "Not found." : "Eser bulunamadi." });
        }

        var title = item.DisplayTitle(lang);
        var titleLower = title.ToLower();
        var exists = await _dbContext.MedyaOgeleri.AnyAsync(x =>
            x.AppUserId == userId.Value && x.Kategori == item.Kategori &&
            (x.CatalogItemId == item.Id || x.Ad.ToLower() == titleLower));
        if (exists)
        {
            return Ok(new { ok = true, message = lang == "en" ? "Already in your list." : "Zaten listende." });
        }

        var row = new MedyaOgesi
        {
            Ad = CleanValue(title, 300)!,
            Kategori = item.Kategori,
            PosterUrl = LiveCatalogService.NormalizePosterUrl(CleanValue(item.PosterUrl, 600)),
            Tur = CleanValue(item.Genres, 240),
            Konu = CleanValue(item.DisplayOverview(lang), 3000),
            Puan = item.Score?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            Fiyat = CleanValue(item.Price, 80),
            AppUserId = userId.Value,
            CatalogItemId = item.Id
        };

        if (IsBookCategory(item.Kategori) && LiveCatalogService.IsMissingSummary(row.Konu))
        {
            var description = await _live.FetchBookDescriptionAsync(row.Ad, item.Creators, lang);
            if (!LiveCatalogService.IsMissingSummary(description))
            {
                row.Konu = CleanValue(await _translator.TranslateIfNeededAsync(description, lang), 3000);
            }
        }

        _dbContext.MedyaOgeleri.Add(row);
        await _dbContext.SaveChangesAsync();
        _feed.InvalidatePersonal(userId.Value);
        return Ok(new { ok = true, message = lang == "en" ? "Added to your list." : "Listene eklendi." });
    }

    [HttpGet]
    public IActionResult Landing(string lang = "tr")
    {
        return RedirectToAction(nameof(Anasayfa), new { lang = NormalizeLang(lang) });
    }

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> Index(string lang = "tr", MedyaKategori kategori = MedyaKategori.Film)
    {
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang = NormalizeLang(lang) });
        }

        if (!Enum.IsDefined(kategori))
        {
            kategori = MedyaKategori.Film;
        }

        var currentLang = NormalizeLang(lang);
        ViewData["Lang"] = currentLang;
        ViewData["SelectedCategory"] = kategori.ToString();
        ViewData["BodyClass"] = "index-page";
        var model = await BuildViewModelAsync(currentLang, kategori, userId.Value);
        return View(model);
    }

    [HttpGet]
    [Authorize]
    public IActionResult RastgeleKategori(string lang = "tr")
    {
        var currentLang = NormalizeLang(lang);
        var kategoriler = Enum.GetValues<MedyaKategori>();
        var secim = kategoriler[Random.Shared.Next(kategoriler.Length)];
        return RedirectToAction(nameof(Index), new { lang = currentLang, kategori = secim });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> Ekle(AnaSayfaViewModel form)
    {
        var lang = NormalizeLang(form.Dil);
        var seciliKategori = Enum.IsDefined(form.SeciliKategori) ? form.SeciliKategori : MedyaKategori.Film;
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang });
        }

        // 1) Katalogdan secildiyse (arama sonucu / detay sayfasi) bilgileri katalogdan al
        CatalogItem? catalogItem = null;
        if (form.YeniOgeCatalogId is > 0)
        {
            catalogItem = await _catalog.GetAsync(form.YeniOgeCatalogId.Value);
            if (catalogItem is not null && catalogItem.Kategori != seciliKategori)
            {
                catalogItem = null;
            }
        }

        if (catalogItem is null && string.IsNullOrWhiteSpace(form.YeniOgeAdi))
        {
            TempData["Mesaj"] = lang == "en" ? "Name cannot be empty." : "Isim bos olamaz.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang, kategori = seciliKategori });
        }

        if (catalogItem is not null)
        {
            form.YeniOgeAdi = catalogItem.DisplayTitle(lang);
            form.YeniOgePosterUrl = FirstNonEmpty(catalogItem.PosterUrl, form.YeniOgePosterUrl);
            form.YeniOgeTur = FirstNonEmpty(catalogItem.Genres, form.YeniOgeTur);
            form.YeniOgeKonu = FirstNonEmpty(catalogItem.DisplayOverview(lang), form.YeniOgeKonu);
            form.YeniOgePuan = catalogItem.Score.HasValue ? catalogItem.Score.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : form.YeniOgePuan;
            form.YeniOgeFiyat = FirstNonEmpty(catalogItem.Price, form.YeniOgeFiyat);
        }
        else
        {
            var typedName = form.YeniOgeAdi!.Trim();
            var userSelectedFromList =
                !string.IsNullOrWhiteSpace(form.YeniOgePosterUrl) ||
                !string.IsNullOrWhiteSpace(form.YeniOgeTur) ||
                !string.IsNullOrWhiteSpace(form.YeniOgeKonu) ||
                !string.IsNullOrWhiteSpace(form.YeniOgePuan) ||
                !string.IsNullOrWhiteSpace(form.YeniOgeFiyat);

            if (!userSelectedFromList)
            {
                // Sadece isim yazildi: katalogda (yoksa canli kaynaklarda) en yakin eseri bul
                var suggestions = await _catalog.SearchAsync(seciliKategori, typedName, lang, 8);
                var best = suggestions.FirstOrDefault();
                if (best is null || (!LiveCatalogService.IsAcceptableMatch(typedName, best.Name) && !LiveCatalogService.IsAcceptableMatch(typedName, best.AltName)))
                {
                    TempData["Mesaj"] = lang == "en"
                        ? "No close result found. Please select from search suggestions."
                        : "Yakin sonuc bulunamadi. Lutfen arama onerilerinden sec.";
                    TempData["MesajTipi"] = "warning";
                    return RedirectToAction(nameof(Index), new { lang, kategori = seciliKategori });
                }

                form.YeniOgeAdi = best.Name;
                form.YeniOgePosterUrl = best.PosterUrl;
                form.YeniOgeTur = best.Genre;
                form.YeniOgeKonu = best.Summary;
                form.YeniOgePuan = best.Score;
                form.YeniOgeFiyat = best.Price;
                form.YeniOgeCatalogId = best.CatalogId;
            }
        }

        var ad = CleanValue(form.YeniOgeAdi, 300)!;
        var catalogId = catalogItem?.Id ?? form.YeniOgeCatalogId;

        // Ayni eser listede zaten var mi? (eski surumde ayni eser defalarca eklenebiliyordu)
        var adLower = ad.ToLower();
        var mevcut = await _dbContext.MedyaOgeleri.FirstOrDefaultAsync(x =>
            x.AppUserId == userId.Value &&
            x.Kategori == seciliKategori &&
            ((catalogId != null && x.CatalogItemId == catalogId) || x.Ad.ToLower() == adLower));
        if (mevcut is not null)
        {
            TempData["Mesaj"] = lang == "en" ? "This item is already in your list." : "Bu oge zaten listende.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang, kategori = seciliKategori });
        }

        var yeniKayit = new MedyaOgesi
        {
            Ad = ad,
            Kategori = seciliKategori,
            PosterUrl = LiveCatalogService.NormalizePosterUrl(CleanValue(form.YeniOgePosterUrl, 600)),
            Tur = CleanValue(form.YeniOgeTur, 240),
            Konu = CleanValue(form.YeniOgeKonu, 3000),
            Puan = CleanValue(form.YeniOgePuan, 80),
            Fiyat = CleanValue(form.YeniOgeFiyat, 80),
            AppUserId = userId.Value,
            CatalogItemId = catalogId is > 0 ? catalogId : null,
            Izlendi = false
        };

        if (IsBookCategory(seciliKategori) && LiveCatalogService.IsMissingSummary(yeniKayit.Konu))
        {
            var description = await LiveCatalogService.WithDeadline(_live.FetchBookDescriptionAsync(yeniKayit.Ad, catalogItem?.Creators, lang), TimeSpan.FromSeconds(3), string.Empty);
            if (!LiveCatalogService.IsMissingSummary(description))
            {
                yeniKayit.Konu = CleanValue(await _translator.TranslateIfNeededAsync(description, lang), 3000);
            }
        }

        if (NeedsMetadata(yeniKayit))
        {
            await FillMissingMetadataAsync(yeniKayit, lang);
        }

        _dbContext.MedyaOgeleri.Add(yeniKayit);
        await _dbContext.SaveChangesAsync();

        TempData["Mesaj"] = lang == "en" ? "Item added." : "Oge eklendi.";
        TempData["MesajTipi"] = "success";

        return RedirectToAction(nameof(Index), new { lang, kategori = seciliKategori });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> Sil(int id, MedyaKategori kategori, string dil = "tr")
    {
        var lang = NormalizeLang(dil);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang });
        }

        var kayit = await _dbContext.MedyaOgeleri.FirstOrDefaultAsync(x => x.Id == id && x.AppUserId == userId.Value);
        if (kayit is null)
        {
            TempData["Mesaj"] = lang == "en" ? "Item not found." : "Kayit bulunamadi.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang, kategori });
        }

        _dbContext.MedyaOgeleri.Remove(kayit);
        await _dbContext.SaveChangesAsync();

        TempData["Mesaj"] = lang == "en" ? "Item removed." : "Oge listeden cikarildi.";
        TempData["MesajTipi"] = "success";
        return RedirectToAction(nameof(Index), new { lang, kategori = kayit.Kategori });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> IzledimYap(int id, MedyaKategori kategori, string dil = "tr", int? degerlendirmeSeviyesi = null)
    {
        var lang = NormalizeLang(dil);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang });
        }

        var kayit = await _dbContext.MedyaOgeleri.FirstOrDefaultAsync(x => x.Id == id && x.AppUserId == userId.Value);
        if (kayit is null)
        {
            TempData["Mesaj"] = lang == "en" ? "Item not found." : "Kayit bulunamadi.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang, kategori });
        }

        var level = NormalizeDegerlendirmeSeviyesi(degerlendirmeSeviyesi);
        if (level == 6)
        {
            // Her kategoride tek bir MUK olabilir. (Eski surumde formdan gelen kategori kullaniliyordu;
            // artik kaydin kendi kategorisi kullaniliyor.)
            var sameCategoryMuks = await _dbContext.MedyaOgeleri
                .Where(x => x.AppUserId == userId.Value && x.Kategori == kayit.Kategori && x.Id != kayit.Id && x.DegerlendirmeSeviyesi == 6)
                .ToListAsync();

            foreach (var row in sameCategoryMuks)
            {
                row.DegerlendirmeSeviyesi = 5;
            }
        }

        kayit.Izlendi = true;
        kayit.DegerlendirmeSeviyesi = level;
        await _dbContext.SaveChangesAsync();
        _feed.InvalidatePersonal(userId.Value);
        return RedirectToAction(nameof(Index), new { lang, kategori = kayit.Kategori });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> ListeyeGeriAl(int id, MedyaKategori kategori, string dil = "tr")
    {
        var lang = NormalizeLang(dil);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang });
        }

        var kayit = await _dbContext.MedyaOgeleri.FirstOrDefaultAsync(x => x.Id == id && x.AppUserId == userId.Value);
        if (kayit is null)
        {
            TempData["Mesaj"] = lang == "en" ? "Item not found." : "Kayit bulunamadi.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang, kategori });
        }

        kayit.Izlendi = false;
        kayit.DegerlendirmeSeviyesi = null;
        await _dbContext.SaveChangesAsync();
        return RedirectToAction(nameof(Index), new { lang, kategori = kayit.Kategori });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize]
    public async Task<IActionResult> RastgeleSec(MedyaKategori kategori, string dil = "tr")
    {
        var lang = NormalizeLang(dil);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang });
        }

        // Eskiden butun kayitlar hafizaya cekiliyordu; artik sadece id/ad cekiliyor
        var kayitlar = await _dbContext.MedyaOgeleri
            .Where(x => x.Kategori == kategori && !x.Izlendi && x.AppUserId == userId.Value)
            .Select(x => new { x.Id, x.Ad })
            .ToListAsync();

        if (kayitlar.Count == 0)
        {
            TempData["Mesaj"] = lang == "en" ? "No items in this category yet." : "Bu kategoride henuz oge yok.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang, kategori });
        }

        var secilen = kayitlar[Random.Shared.Next(kayitlar.Count)];
        TempData["RastgeleSonuc"] = secilen.Ad;
        TempData["RastgeleSonucId"] = secilen.Id;
        return RedirectToAction(nameof(Index), new { lang, kategori });
    }

    public IActionResult Privacy(string lang = "tr")
    {
        ViewData["Lang"] = NormalizeLang(lang);
        return View();
    }

    /// <summary>
    /// Ekle kutusundaki canli arama (index sayfasindaki JavaScript cagirir).
    /// JSON bicimi eski surumle ayni; sadece "catalogId" alani eklendi.
    /// </summary>
    /// <summary>Anasayfadaki arama cubugu: tum kategorilerde katalog aramasi.</summary>
    [HttpGet]
    [EnableRateLimiting("search")]
    public async Task<IActionResult> AramaHepsi(string? q, string lang = "tr")
    {
        List<CatalogService.GenelSonuc> results;
        try
        {
            // Yeni harf yazilinca tarayici istegi iptal eder; sorgu da sunucuda dursun
            results = await _catalog.SearchAllAsync(q ?? string.Empty, NormalizeLang(lang), 20, HttpContext.RequestAborted);
        }
        catch (Exception) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }

        return Json(new
        {
            items = results.Select(r => new
            {
                id = r.Eser.CatalogId,
                kategori = r.Kategori.ToString(),
                name = r.Eser.Name,
                altName = r.Eser.AltName,
                year = r.Eser.Year,
                genre = r.Eser.Genre,
                score = r.Eser.Score,
                posterUrl = r.Eser.PosterUrl
            })
        });
    }

    [HttpGet]
    [Authorize]
    [EnableRateLimiting("search")]
    public async Task<IActionResult> SearchCatalog(MedyaKategori kategori, string q, string lang = "tr")
    {
        var currentLang = NormalizeLang(lang);
        var query = (q ?? string.Empty).Trim();
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return Unauthorized();
        }

        if (query.Length < 1)
        {
            return Json(new
            {
                items = Array.Empty<CatalogSuggestionViewModel>(),
                message = currentLang == "en" ? "Type at least 1 character." : "En az 1 karakter yaz."
            });
        }

        var providerResults = await _catalog.SearchAsync(kategori, query, currentLang, 12);
        var listResults = await SearchFromUserListAsync(query, kategori, userId.Value);

        var results = listResults
            .Concat(providerResults)
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.OrderByDescending(x => x.CatalogId.HasValue).First())
            .Take(12)
            .ToList();

        if (results.Count == 0)
        {
            var noResult = kategori switch
            {
                MedyaKategori.Anime => currentLang == "en" ? "No anime found." : "Boyle bir anime yok.",
                MedyaKategori.Manga => currentLang == "en" ? "No manga found." : "Boyle bir manga yok.",
                MedyaKategori.Kitap => currentLang == "en" ? "No book found." : "Boyle bir kitap yok.",
                MedyaKategori.Dizi => currentLang == "en" ? "No series found." : "Boyle bir dizi yok.",
                MedyaKategori.Film => currentLang == "en" ? "No movie found." : "Boyle bir film yok.",
                MedyaKategori.Oyun => currentLang == "en" ? "No game found." : "Boyle bir oyun yok.",
                MedyaKategori.CizgiFilm => currentLang == "en" ? "No cartoon found." : "Boyle bir cizgi film yok.",
                MedyaKategori.CizgiRoman => currentLang == "en" ? "No comic found." : "Boyle bir cizgi roman yok.",
                MedyaKategori.Webtoon => currentLang == "en" ? "No webtoon found." : "Boyle bir webtoon yok.",
                _ => currentLang == "en" ? "No result found." : "Sonuc bulunamadi."
            };

            return Json(new
            {
                items = Array.Empty<CatalogSuggestionViewModel>(),
                message = noResult
            });
        }

        return Json(new
        {
            items = results,
            message = string.Empty
        });
    }

    [HttpGet]
    [Authorize]
    public async Task<IActionResult> Detay(string lang = "tr", MedyaKategori kategori = MedyaKategori.Film, int? id = null, string? ad = null, long? catalogId = null)
    {
        var currentLang = NormalizeLang(lang);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction("Login", "Account", new { lang = currentLang });
        }

        var detail = await BuildDetayViewModelAsync(currentLang, kategori, userId.Value, id, ad, catalogId);
        if (detail is null)
        {
            TempData["Mesaj"] = currentLang == "en" ? "Content not found." : "Icerik bulunamadi.";
            TempData["MesajTipi"] = "warning";
            return RedirectToAction(nameof(Index), new { lang = currentLang, kategori });
        }

        ViewData["Lang"] = currentLang;
        ViewData["SelectedCategory"] = detail.Kategori.ToString();
        ViewData["BodyClass"] = "detail-page";
        return View(detail);
    }

    [HttpGet]
    [Authorize]
    public IActionResult Settings(string lang = "tr")
    {
        var currentLang = NormalizeLang(lang);
        ViewData["Lang"] = currentLang;
        ViewData["SelectedCategory"] = MedyaKategori.Film.ToString();
        ViewData["BodyClass"] = "settings-page";
        return View();
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }

    // ------------------------------------------------------------------
    // Detay sayfasi
    // ------------------------------------------------------------------

    private async Task<MedyaDetayViewModel?> BuildDetayViewModelAsync(string lang, MedyaKategori kategori, int userId, int? id, string? ad, long? catalogId)
    {
        MedyaOgesi? row = null;
        if (id.HasValue)
        {
            row = await _dbContext.MedyaOgeleri.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.Value && x.AppUserId == userId);
            if (row is not null)
            {
                kategori = row.Kategori;
            }
        }

        CatalogItem? item = null;
        var wantedCatalogId = catalogId ?? row?.CatalogItemId;
        if (wantedCatalogId is > 0)
        {
            item = await _catalog.GetAsync(wantedCatalogId.Value);
            if (item is not null && row is null)
            {
                kategori = item.Kategori;
            }
        }

        if (row is null && item is not null)
        {
            row = await _dbContext.MedyaOgeleri.AsNoTracking()
                .FirstOrDefaultAsync(x => x.AppUserId == userId && x.CatalogItemId == item.Id);
        }

        if (row is null && !string.IsNullOrWhiteSpace(ad))
        {
            var rawName = ad.Trim().ToLower();
            row = await _dbContext.MedyaOgeleri.AsNoTracking()
                .FirstOrDefaultAsync(x => x.AppUserId == userId && x.Kategori == kategori && x.Ad.ToLower() == rawName);
        }

        var name = item?.Title ?? row?.Ad ?? ad?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        // Katalogda kayit yoksa isimle en yakin eseri bul (katalog -> canli)
        CatalogSuggestionViewModel best;
        List<CatalogSuggestionViewModel> suggestions;
        if (item is not null)
        {
            suggestions = new List<CatalogSuggestionViewModel>();
            best = new CatalogSuggestionViewModel
            {
                CatalogId = item.Id,
                Name = item.DisplayTitle(lang),
                AltName = item.Title,
                Genre = item.Genres ?? string.Empty,
                PosterUrl = item.PosterUrl ?? string.Empty,
                Summary = item.DisplayOverview(lang),
                Score = item.Score?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                Price = item.Price ?? string.Empty,
                ReleaseDate = item.ReleaseDate?.ToString("yyyy-MM-dd") ?? item.Year?.ToString() ?? string.Empty,
                Creator = item.Creators ?? string.Empty,
                Cast = item.CastText ?? string.Empty,
                TrailerUrl = item.TrailerUrl ?? string.Empty
            };
        }
        else
        {
            suggestions = await _catalog.SearchAsync(kategori, name, lang, 6);
            best = suggestions.FirstOrDefault() ?? new CatalogSuggestionViewModel { Name = name };
            if (best.CatalogId is > 0)
            {
                item = await _catalog.GetAsync(best.CatalogId.Value);
            }
        }

        // Oyuncu kartlari, gorseller, fragman: hala canli kaynaklardan (katalogda tutulmuyor)
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan Left(double max) => TimeSpan.FromSeconds(Math.Max(0.3, Math.Min(max, 5 - deadline.Elapsed.TotalSeconds)));
        var extras = await LiveCatalogService.WithDeadline(_live.FetchDetailExtrasAsync(kategori, name, lang), Left(3.5), new LiveCatalogService.DetailExtras());
        if (LiveCatalogService.NeedsExtraFallback(kategori, extras) && deadline.Elapsed.TotalSeconds < 4 &&
            !string.IsNullOrWhiteSpace(best.Name) &&
            !string.Equals(best.Name, name, StringComparison.OrdinalIgnoreCase))
        {
            var byBestName = await LiveCatalogService.WithDeadline(_live.FetchDetailExtrasAsync(kategori, best.Name, lang), Left(2), new LiveCatalogService.DetailExtras());
            extras = LiveCatalogService.MergeExtras(extras, byBestName);
        }

        if (LiveCatalogService.NeedsExtraFallback(kategori, extras) && deadline.Elapsed.TotalSeconds < 4)
        {
            var altNames = suggestions
                .Select(x => x.Name?.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Where(x => !string.Equals(x, name, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToList();

            foreach (var alt in altNames)
            {
                var byAlt = await LiveCatalogService.WithDeadline(_live.FetchDetailExtrasAsync(kategori, alt!, lang), Left(2), new LiveCatalogService.DetailExtras());
                extras = LiveCatalogService.MergeExtras(extras, byAlt);
                if (!LiveCatalogService.NeedsExtraFallback(kategori, extras))
                {
                    break;
                }
            }
        }

        var trailer = LiveCatalogService.FirstNonEmpty(extras.TrailerUrl, best.TrailerUrl);
        var trailerEmbed = LiveCatalogService.ToEmbedUrl(trailer);
        var isDirectVideo = LiveCatalogService.IsDirectVideo(trailerEmbed);

        var genre = row?.Tur;
        if (string.IsNullOrWhiteSpace(genre))
        {
            genre = LiveCatalogService.FirstNonEmpty(best.Genre, extras.Genre);
        }
        genre = await _translator.TranslateIfNeededAsync(genre, lang);

        var isBook = IsBookCategory(kategori);
        var summary = LiveCatalogService.IsMissingSummary(row?.Konu) ? null : row!.Konu;
        if (LiveCatalogService.IsMissingSummary(summary))
        {
            summary = new[] { best.Summary, extras.Summary }.FirstOrDefault(x => !LiveCatalogService.IsMissingSummary(x));
        }
        if (isBook && LiveCatalogService.IsMissingSummary(summary))
        {
            summary = await LiveCatalogService.WithDeadline(_live.FetchBookDescriptionAsync(name, LiveCatalogService.FirstNonEmpty(best.Creator, extras.Creator, extras.Cast), lang), Left(3), string.Empty);
        }
        summary = await _translator.TranslateIfNeededAsync(summary, lang);

        // Eski surumde kitaplarin "tur" alanina yazar adi yaziliyordu: o durumda gercek turu goster
        if (isBook && !string.IsNullOrWhiteSpace(genre) &&
            (string.Equals(genre, best.Creator, StringComparison.OrdinalIgnoreCase) || string.Equals(genre, extras.Cast, StringComparison.OrdinalIgnoreCase)))
        {
            genre = await _translator.TranslateIfNeededAsync(LiveCatalogService.FirstNonEmpty(extras.Genre, best.Genre == genre ? string.Empty : best.Genre), lang);
        }

        var release = LiveCatalogService.FirstNonEmpty(best.ReleaseDate, extras.ReleaseDate);
        var creator = await _translator.TranslateIfNeededAsync(LiveCatalogService.FirstNonEmpty(best.Creator, extras.Creator), lang);
        var castText = await _translator.TranslateIfNeededAsync(LiveCatalogService.FirstNonEmpty(best.Cast, extras.Cast), lang);

        var model = new MedyaDetayViewModel
        {
            Dil = lang,
            Kategori = kategori,
            KayitId = row?.Id,
            CatalogId = item?.Id ?? best.CatalogId,
            ListedeMi = row is not null && !row.Izlendi,
            TamamlandiMi = row?.Izlendi ?? false,
            Ad = row?.Ad ?? best.Name,
            PosterUrl = LiveCatalogService.FirstNonEmpty(row?.PosterUrl, best.PosterUrl, extras.Images.FirstOrDefault()),
            Tur = genre ?? string.Empty,
            Konu = summary ?? string.Empty,
            Puan = LiveCatalogService.FirstNonEmpty(row?.Puan, best.Score),
            Fiyat = LiveCatalogService.FirstNonEmpty(row?.Fiyat, best.Price),
            YayinTarihi = release ?? string.Empty,
            Oyuncular = castText ?? string.Empty,
            Yapimci = creator ?? string.Empty,
            FragmanUrl = trailer,
            FragmanEmbedUrl = trailerEmbed,
            FragmanDogrudanVideo = isDirectVideo,
            Gorseller = extras.Images,
            OyuncuKartlari = extras.CastCards
        };

        if (string.IsNullOrWhiteSpace(model.FragmanUrl) && !isBook)
        {
            model.FragmanUrl = $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(model.Ad + " trailer")}";
        }

        // Benzer icerikler: once katalogdan (hizli), yetmezse canli kaynaklardan
        var benzer = item is not null
            ? await _catalog.GetSimilarAsync(item, lang)
            : new List<CatalogSuggestionViewModel>();
        if (benzer.Count < 4)
        {
            var liveSimilar = await LiveCatalogService.WithDeadline(_live.BuildSimilarSuggestionsAsync(kategori, model.Ad, model.Tur, lang), Left(2.5), new List<CatalogSuggestionViewModel>());
            benzer = benzer.Concat(liveSimilar).ToList();
        }

        model.BenzerIcerikler = benzer
            .Where(x => !string.Equals(x.Name, model.Ad, StringComparison.OrdinalIgnoreCase))
            .Where(x => model.CatalogId is null || x.CatalogId != model.CatalogId)
            .GroupBy(x => x.Name.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .Take(8)
            .ToList();

        return model;
    }

    // ------------------------------------------------------------------
    // Liste sayfasi
    // ------------------------------------------------------------------

    private async Task<AnaSayfaViewModel> BuildViewModelAsync(string? lang, MedyaKategori seciliKategori, int userId)
    {
        var currentLang = NormalizeLang(lang);

        await EnrichMissingMetadataInCategoryAsync(seciliKategori, userId, currentLang);

        var seciliListe = await _dbContext.MedyaOgeleri
            .AsNoTracking()
            .Where(x => x.Kategori == seciliKategori && x.AppUserId == userId)
            .OrderByDescending(x => x.OlusturmaTarihi).ThenByDescending(x => x.Id)
            .ToListAsync();

        foreach (var item in seciliListe)
        {
            item.Tur = await _translator.TranslateIfNeededAsync(item.Tur, currentLang);
            item.Konu = await _translator.TranslateIfNeededAsync(item.Konu, currentLang);
        }

        var adetler = await _dbContext.MedyaOgeleri
            .Where(x => x.AppUserId == userId && !x.Izlendi)
            .GroupBy(x => x.Kategori)
            .Select(g => new { Kategori = g.Key, Adet = g.Count() })
            .ToListAsync();

        var kategoriAdetleri = Enum.GetValues<MedyaKategori>()
            .ToDictionary(k => k, k => 0);

        foreach (var item in adetler)
        {
            kategoriAdetleri[item.Kategori] = item.Adet;
        }

        return new AnaSayfaViewModel
        {
            Dil = currentLang,
            SeciliKategori = seciliKategori,
            SeciliKategoriOgeleri = seciliListe,
            SeciliKategoriListeOgeleri = seciliListe.Where(x => !x.Izlendi).ToList(),
            SeciliKategoriIzlenenOgeleri = seciliListe.Where(x => x.Izlendi).ToList(),
            RastgeleSecilenOge = TempData["RastgeleSonuc"] as string,
            RastgeleSecilenDetay = FindRandomDetailFromTempData(seciliListe),
            KategoriAdetleri = kategoriAdetleri
        };
    }

    private static string NormalizeLang(string? lang) => LiveCatalogService.NormalizeLang(lang);

    private static bool IsBookCategory(MedyaKategori k) =>
        k is MedyaKategori.Kitap or MedyaKategori.CizgiRoman;

    private static string FirstNonEmpty(params string?[] values) => LiveCatalogService.FirstNonEmpty(values);

    private static int NormalizeDegerlendirmeSeviyesi(int? level)
    {
        if (!level.HasValue)
        {
            return 4;
        }

        return Math.Clamp(level.Value, 1, 6);
    }

    private static string? CleanValue(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private MedyaOgesi? FindRandomDetailFromTempData(List<MedyaOgesi> seciliListe)
    {
        var idRaw = TempData["RastgeleSonucId"]?.ToString();
        if (!int.TryParse(idRaw, out var randomId))
        {
            return null;
        }

        return seciliListe.FirstOrDefault(x => x.Id == randomId);
    }

    private int? GetCurrentUserId()
    {
        var idValue = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(idValue, out var id) ? id : null;
    }

    private static bool NeedsMetadata(MedyaOgesi row)
    {
        if (string.IsNullOrWhiteSpace(row.PosterUrl) ||
            string.IsNullOrWhiteSpace(row.Tur) ||
            LiveCatalogService.IsMissingSummary(row.Konu))
        {
            return true;
        }

        if (row.Kategori == MedyaKategori.Oyun)
        {
            return string.IsNullOrWhiteSpace(row.Fiyat);
        }

        if (row.Kategori == MedyaKategori.Kitap || row.Kategori == MedyaKategori.CizgiRoman || row.Kategori == MedyaKategori.Webtoon)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(row.Puan);
    }

    /// <summary>
    /// Eksik bilgili liste ogelerini tamamlar. Eskiden her sayfa acilisinda 16'ya kadar dis istek
    /// atiliyordu (bilgisi hic bulunamayan ogeler icin sonsuza kadar). Artik:
    ///  - sayfa basina en fazla 3 oge,
    ///  - ayni oge 6 saatte bir kez denenir.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTime> MetadataAttempts = new();

    private async Task EnrichMissingMetadataInCategoryAsync(MedyaKategori kategori, int userId, string lang)
    {
        var rows = await _dbContext.MedyaOgeleri
            .Where(x => x.AppUserId == userId && x.Kategori == kategori)
            .OrderByDescending(x => x.OlusturmaTarihi)
            .Take(40)
            .ToListAsync();

        var now = DateTime.UtcNow;
        var targets = rows
            .Where(NeedsMetadata)
            .Where(x => !MetadataAttempts.TryGetValue(x.Id, out var last) || now - last > TimeSpan.FromHours(6))
            .Take(3)
            .ToList();
        if (targets.Count == 0)
        {
            return;
        }

        if (MetadataAttempts.Count > 100_000)
        {
            MetadataAttempts.Clear();
        }

        var changed = false;
        foreach (var item in targets)
        {
            MetadataAttempts[item.Id] = now;
            try
            {
                changed |= await FillMissingMetadataAsync(item, lang);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Eksik bilgi tamamlanamadi: {Ad}", item.Ad);
            }
        }

        if (changed)
        {
            await _dbContext.SaveChangesAsync();
        }
    }

    private async Task<bool> FillMissingMetadataAsync(MedyaOgesi item, string lang)
    {
        var suggestions = await _catalog.SearchAsync(item.Kategori, item.Ad, lang, 5);
        var best = suggestions.FirstOrDefault(x => LiveCatalogService.IsAcceptableMatch(item.Ad, x.Name) || LiveCatalogService.IsAcceptableMatch(item.Ad, x.AltName));
        if (best is null)
        {
            return false;
        }

        var changed = false;
        if (item.CatalogItemId is null && best.CatalogId is > 0)
        {
            item.CatalogItemId = best.CatalogId;
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(item.PosterUrl) && !string.IsNullOrWhiteSpace(best.PosterUrl))
        {
            item.PosterUrl = LiveCatalogService.NormalizePosterUrl(CleanValue(best.PosterUrl, 600));
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(item.Tur) && !string.IsNullOrWhiteSpace(best.Genre))
        {
            item.Tur = CleanValue(await _translator.TranslateIfNeededAsync(best.Genre, lang), 240);
            changed = true;
        }

        if (LiveCatalogService.IsMissingSummary(item.Konu))
        {
            var summary = LiveCatalogService.IsMissingSummary(best.Summary) ? null : best.Summary;
            if (summary is null && IsBookCategory(item.Kategori))
            {
                summary = await LiveCatalogService.WithDeadline(_live.FetchBookDescriptionAsync(best.Name, best.Creator, lang), TimeSpan.FromSeconds(3), string.Empty);
            }

            if (!LiveCatalogService.IsMissingSummary(summary))
            {
                item.Konu = CleanValue(await _translator.TranslateIfNeededAsync(summary, lang), 3000);
                changed = true;
            }
        }

        // Eski kayitlarda kitap "tur"u yazar adiydi
        if (IsBookCategory(item.Kategori) && !string.IsNullOrWhiteSpace(item.Tur) && !string.IsNullOrWhiteSpace(best.Creator) &&
            string.Equals(item.Tur.Trim(), best.Creator.Trim(), StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(best.Genre) && !string.Equals(best.Genre, best.Creator, StringComparison.OrdinalIgnoreCase))
        {
            item.Tur = CleanValue(await _translator.TranslateIfNeededAsync(best.Genre, lang), 240);
            changed = true;
        }

        if (item.Kategori == MedyaKategori.Oyun)
        {
            if (string.IsNullOrWhiteSpace(item.Fiyat) && !string.IsNullOrWhiteSpace(best.Price))
            {
                item.Fiyat = CleanValue(best.Price, 80);
                changed = true;
            }
        }
        else if (item.Kategori != MedyaKategori.Kitap && item.Kategori != MedyaKategori.CizgiRoman && item.Kategori != MedyaKategori.Webtoon)
        {
            if (string.IsNullOrWhiteSpace(item.Puan) && !string.IsNullOrWhiteSpace(best.Score))
            {
                item.Puan = CleanValue(best.Score, 80);
                changed = true;
            }
        }

        return changed;
    }

    private async Task<List<CatalogSuggestionViewModel>> SearchFromUserListAsync(string query, MedyaKategori kategori, int userId)
    {
        var rows = await _dbContext.MedyaOgeleri
            .AsNoTracking()
            .Where(x => x.AppUserId == userId && x.Kategori == kategori)
            .Select(x => new { x.Ad, x.PosterUrl, x.Tur, x.Konu, x.Puan, x.Fiyat, x.CatalogItemId })
            .ToListAsync();

        var local = rows
            .Where(x => !string.IsNullOrWhiteSpace(x.Ad))
            .GroupBy(x => x.Ad, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(x => new CatalogSuggestionViewModel
            {
                CatalogId = x.CatalogItemId,
                Name = x.Ad,
                PosterUrl = LiveCatalogService.NormalizePosterUrl(x.PosterUrl) ?? string.Empty,
                Genre = x.Tur ?? string.Empty,
                Summary = x.Konu ?? string.Empty,
                Score = x.Puan ?? string.Empty,
                Price = x.Fiyat ?? string.Empty
            })
            .ToList();

        // Kendi listendeki sonuclar sadece gercekten eslesiyorsa gosterilsin
        var q = TextNormalizer.Fold(query);
        return LiveCatalogService.RankFuzzy(query, local)
            .Where(x => TextNormalizer.Fold(x.Name).Contains(q, StringComparison.Ordinal) || LiveCatalogService.IsAcceptableMatch(query, x.Name))
            .Take(3)
            .ToList();
    }
}
