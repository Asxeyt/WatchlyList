using System.Security.Claims;
using KategoriSecici.Data;
using KategoriSecici.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Controllers;

public record ListeOzeti(MedyaKategori Kategori, int Toplam, int Biten, List<string> Kapaklar);
public record SonEklenen(int Id, string Ad, MedyaKategori Kategori, string? PosterUrl, bool Izlendi, int? Seviye, DateTime Tarih);

public class ListelerViewModel
{
    public string Lang { get; set; } = "tr";
    public List<ListeOzeti> Listeler { get; set; } = new();
    public List<SonEklenen> SonEklenenler { get; set; } = new();
    public List<SonEklenen> TumEserler { get; set; } = new();
    public int Toplam { get; set; }
    public int Biten { get; set; }
    public int Favori { get; set; }
}

[Authorize]
[Route("Listeler")]
public class ListelerController : Controller
{
    private readonly AppDbContext _db;
    public ListelerController(AppDbContext db) => _db = db;

    [HttpGet("")]
    public async Task<IActionResult> Index(string lang = "tr")
    {
        lang = lang == "en" ? "en" : "tr";
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return RedirectToAction("Login", "Account", new { lang });
        }

        var rows = await _db.MedyaOgeleri.AsNoTracking()
            .Where(x => x.AppUserId == userId)
            .Select(x => new { x.Id, x.Ad, x.Kategori, x.PosterUrl, x.Izlendi, x.DegerlendirmeSeviyesi, x.OlusturmaTarihi })
            .ToListAsync();

        var tumu = rows.OrderByDescending(r => r.OlusturmaTarihi).ThenByDescending(r => r.Id)
            .Select(r => new SonEklenen(r.Id, r.Ad, r.Kategori, r.PosterUrl, r.Izlendi, r.DegerlendirmeSeviyesi, r.OlusturmaTarihi))
            .ToList();

        var model = new ListelerViewModel
        {
            Lang = lang,
            Toplam = rows.Count,
            Biten = rows.Count(r => r.Izlendi),
            Favori = rows.Count(r => r.DegerlendirmeSeviyesi >= 5),
            Listeler = Enum.GetValues<MedyaKategori>().Select(k =>
            {
                var items = rows.Where(r => r.Kategori == k).OrderByDescending(r => r.OlusturmaTarihi).ToList();
                return new ListeOzeti(k, items.Count, items.Count(r => r.Izlendi),
                    items.Where(r => !string.IsNullOrWhiteSpace(r.PosterUrl)).Take(4).Select(r => r.PosterUrl!).ToList());
            }).ToList(),
            SonEklenenler = tumu.Take(12).ToList(),
            TumEserler = tumu
        };

        ViewData["Lang"] = lang;
        ViewData["Title"] = lang == "en" ? "My Lists" : "Listelerim";
        return View(model);
    }
}
