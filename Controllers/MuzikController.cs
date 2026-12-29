using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace KategoriSecici.Controllers;

/// <summary>
/// Arka plan muzigi calma listesi.
/// wwwroot/media/music klasorune .mp3 / .ogg / .m4a / .opus dosyasi koymak yeterli.
/// Sarki adi dosya adindan gelir ("Beethoven - Moonlight Sonata.mp3").
/// Istenirse ayni klasordeki playlist.json ile sira ve isimler belirlenebilir:
///   [ { "file": "moonlight.mp3", "title": "Beethoven - Moonlight Sonata" }, ... ]
/// </summary>
public class MuzikController : Controller
{
    private static readonly string[] Extensions = { ".mp3", ".ogg", ".m4a", ".opus", ".webm" };
    private readonly IWebHostEnvironment _env;

    public MuzikController(IWebHostEnvironment env)
    {
        _env = env;
    }

    [HttpGet]
    [ResponseCache(Duration = 300)]
    public IActionResult Liste()
    {
        var dir = Path.Combine(_env.WebRootPath, "media", "music");
        if (!Directory.Exists(dir))
        {
            return Json(Array.Empty<object>());
        }

        var files = Directory.GetFiles(dir)
            .Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Select(Path.GetFileName)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f!)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var manifest = Path.Combine(dir, "playlist.json");
        if (System.IO.File.Exists(manifest))
        {
            try
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(manifest));
                foreach (var row in doc.RootElement.EnumerateArray())
                {
                    var file = row.TryGetProperty("file", out var f) ? f.GetString() : null;
                    if (string.IsNullOrWhiteSpace(file) || !files.Contains(file, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    order.Add(file);
                    if (row.TryGetProperty("title", out var t) && !string.IsNullOrWhiteSpace(t.GetString()))
                    {
                        titles[file] = t.GetString()!;
                    }
                }
            }
            catch (JsonException)
            {
                // bozuk playlist.json: dosya adlarini kullan
            }
        }

        var ordered = order.Concat(files.Where(f => !order.Contains(f, StringComparer.OrdinalIgnoreCase))).ToList();
        return Json(ordered.Select(f => new
        {
            url = "/media/music/" + Uri.EscapeDataString(f),
            title = titles.TryGetValue(f, out var title) ? title : Path.GetFileNameWithoutExtension(f).Replace('_', ' ')
        }));
    }
}
