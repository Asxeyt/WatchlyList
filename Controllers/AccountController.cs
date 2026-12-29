using System.Security.Claims;
using KategoriSecici.Data;
using KategoriSecici.Models;
using KategoriSecici.ViewModels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace KategoriSecici.Controllers;

public class AccountController : Controller
{
    private readonly AppDbContext _dbContext;
    private readonly PasswordHasher<AppUser> _passwordHasher;
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;

    public AccountController(AppDbContext dbContext, PasswordHasher<AppUser> passwordHasher, IConfiguration configuration, IWebHostEnvironment environment)
    {
        _dbContext = dbContext;
        _passwordHasher = passwordHasher;
        _configuration = configuration;
        _environment = environment;
    }

    [HttpGet]
    public IActionResult Login(string lang = "tr", string? returnUrl = null, string? errorMessage = null)
    {
        var currentLang = NormalizeLang(lang);
        ViewData["Lang"] = currentLang;
        ViewData["BodyClass"] = "auth-page";
        ViewData["HideTopNav"] = true;
        return View(new LoginViewModel
        {
            Lang = currentLang,
            ReturnUrl = returnUrl,
            ErrorMessage = errorMessage
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        model.Lang = NormalizeLang(model.Lang);
        ViewData["Lang"] = model.Lang;
        ViewData["BodyClass"] = "auth-page";
        ViewData["HideTopNav"] = true;

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var requestedUserName = NormalizeUserName(model.UserName);
        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(x => x.UserName.ToLower() == requestedUserName.ToLower());

        if (user is null)
        {
            model.ErrorMessage = model.Lang == "en" ? "Invalid username or password." : "Kullanici adi veya parola hatali.";
            return View(model);
        }

        var verify = string.IsNullOrWhiteSpace(user.PasswordHash)
            ? PasswordVerificationResult.Failed
            : _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, model.Password);
        if (verify == PasswordVerificationResult.Failed)
        {
            model.ErrorMessage = model.Lang == "en" ? "Invalid username or password." : "Kullanici adi veya parola hatali.";
            return View(model);
        }

        if (verify == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = _passwordHasher.HashPassword(user, model.Password);
            await _dbContext.SaveChangesAsync();
        }

        await SignInAsync(user, model.RememberMe);
        return RedirectToSafeReturn(model.ReturnUrl, model.Lang);
    }

    [HttpGet]
    public IActionResult Register(string lang = "tr", string? returnUrl = null)
    {
        var currentLang = NormalizeLang(lang);
        ViewData["Lang"] = currentLang;
        ViewData["BodyClass"] = "auth-page";
        ViewData["HideTopNav"] = true;
        return View(new RegisterViewModel
        {
            Lang = currentLang,
            ReturnUrl = returnUrl
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Register(RegisterViewModel model)
    {
        model.Lang = NormalizeLang(model.Lang);
        ViewData["Lang"] = model.Lang;
        ViewData["BodyClass"] = "auth-page";
        ViewData["HideTopNav"] = true;

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var requestedUserName = NormalizeUserName(model.UserName);
        if (requestedUserName.Length < 3 || requestedUserName.Length > 30 ||
            !string.Equals(requestedUserName, (model.UserName ?? string.Empty).Trim(), StringComparison.Ordinal))
        {
            model.ErrorMessage = model.Lang == "en"
                ? "Username must be 3-30 characters: letters, numbers, _ and . only."
                : "Kullanici adi 3-30 karakter olmali; sadece harf, rakam, _ ve . kullanilabilir.";
            return View(model);
        }

        var userNameTaken = await _dbContext.AppUsers.AnyAsync(x => x.UserName.ToLower() == requestedUserName.ToLower());
        if (userNameTaken)
        {
            model.ErrorMessage = model.Lang == "en" ? "Username is already taken." : "Bu kullanici adi dolu.";
            return View(model);
        }

        var user = new AppUser
        {
            UserName = requestedUserName,
            // E-posta kullanilmiyor; veritabanindaki zorunlu kolon icin benzersiz bir yer tutucu
            Email = $"{Guid.NewGuid():N}@local.watchly",
            DisplayName = requestedUserName, // gorunen ad = kullanici adi
            EmailVerified = true,
            AuthProvider = "local"
        };
        user.PasswordHash = _passwordHasher.HashPassword(user, model.Password);

        _dbContext.AppUsers.Add(user);
        try
        {
            await _dbContext.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Ayni anda ayni kullanici adiyla iki kayit (benzersiz indeks yakaladi)
            model.ErrorMessage = model.Lang == "en" ? "Username is already taken." : "Bu kullanici adi dolu.";
            return View(model);
        }

        await SignInAsync(user, true);
        return RedirectToSafeReturn(model.ReturnUrl, model.Lang);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(string lang = "tr")
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login), new { lang = NormalizeLang(lang) });
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> DeleteAccount(DeleteAccountViewModel model)
    {
        var lang = NormalizeLang(model.Lang);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction(nameof(Login), new { lang });
        }

        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(x => x.Id == userId.Value);
        if (user is null)
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return RedirectToAction(nameof(Login), new { lang });
        }

        var verify = string.IsNullOrWhiteSpace(user.PasswordHash)
            ? PasswordVerificationResult.Failed
            : _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, model.Password ?? string.Empty);
        if (verify == PasswordVerificationResult.Failed)
        {
            TempData["AccountDeleteError"] = lang == "en" ? "Wrong password." : "Parola yanlis.";
            return RedirectBackOrProfile(lang);
        }

        var userItems = await _dbContext.MedyaOgeleri.Where(x => x.AppUserId == user.Id).ToListAsync();
        _dbContext.MedyaOgeleri.RemoveRange(userItems);
        var media = await _dbContext.AppUserMedias.FirstOrDefaultAsync(x => x.AppUserId == user.Id);
        if (media is not null)
        {
            _dbContext.AppUserMedias.Remove(media);
        }
        _dbContext.Friendships.RemoveRange(_dbContext.Friendships.Where(x => x.RequesterId == user.Id || x.AddresseeId == user.Id));
        _dbContext.DirectMessages.RemoveRange(_dbContext.DirectMessages.Where(x => x.SenderId == user.Id || x.ReceiverId == user.Id));
        _dbContext.AppUsers.Remove(user);
        await _dbContext.SaveChangesAsync();

        var userDir = Path.Combine(_environment.WebRootPath, "user-media", user.Id.ToString());
        if (Directory.Exists(userDir))
        {
            Directory.Delete(userDir, true);
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Register), new { lang });
    }

    [Authorize]
    [HttpGet]
    public IActionResult Profile(string lang = "tr")
    {
        // Kendi profilin artik herkesin gordugu profil sayfasiyla ayni (/u/kullaniciadi)
        var name = User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return RedirectToAction(nameof(Login), new { lang = NormalizeLang(lang) });
        }

        return RedirectToAction("UserProfile", "Social", new { userName = name, lang = NormalizeLang(lang) });
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UploadProfileMedia(IFormFile? coverFile, IFormFile? avatarFile, double? avatarZoom, int? avatarPosX, int? avatarPosY, string lang = "tr")
    {
        var currentLang = NormalizeLang(lang);
        var userId = GetCurrentUserId();
        if (userId is null)
        {
            return RedirectToAction(nameof(Login), new { lang = currentLang });
        }

        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(x => x.Id == userId.Value);
        if (user is null)
        {
            return RedirectToAction(nameof(Login), new { lang = currentLang });
        }

        var media = await _dbContext.AppUserMedias.FirstOrDefaultAsync(x => x.AppUserId == user.Id);
        if (media is null)
        {
            media = new AppUserMedia
            {
                AppUserId = user.Id
            };
            _dbContext.AppUserMedias.Add(media);
        }

        if (coverFile is not null && coverFile.Length > 0)
        {
            var coverData = await ReadImageDataAsync(coverFile);
            if (coverData is not null)
            {
                media.CoverBytes = coverData.Value.Bytes;
                media.CoverContentType = coverData.Value.ContentType;
                media.UpdatedAt = DateTime.UtcNow;
                user.CoverImagePath = BuildProfileMediaUrl(user.Id, "cover", media.UpdatedAt);
            }
        }

        if (avatarFile is not null && avatarFile.Length > 0)
        {
            var avatarData = await ReadImageDataAsync(avatarFile);
            if (avatarData is not null)
            {
                media.AvatarBytes = avatarData.Value.Bytes;
                media.AvatarContentType = avatarData.Value.ContentType;
                media.UpdatedAt = DateTime.UtcNow;
                user.AvatarImagePath = BuildProfileMediaUrl(user.Id, "avatar", media.UpdatedAt);
            }
        }

        if (avatarZoom.HasValue)
        {
            user.AvatarZoom = Math.Clamp(avatarZoom.Value, 1.0, 2.5);
        }

        if (avatarPosX.HasValue)
        {
            user.AvatarPosX = Math.Clamp(avatarPosX.Value, 0, 100);
        }

        if (avatarPosY.HasValue)
        {
            user.AvatarPosY = Math.Clamp(avatarPosY.Value, 0, 100);
        }

        await _dbContext.SaveChangesAsync();
        KategoriSecici.Services.NavAvatarService.Invalidate(HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), user.Id);
        return RedirectToAction("UserProfile", "Social", new { userName = user.UserName, lang = currentLang });
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> ProfileMedia(int? userId = null, string type = "avatar")
    {
        var currentUserId = userId ?? GetCurrentUserId();
        if (currentUserId is null)
        {
            return NotFound();
        }

        var media = await _dbContext.AppUserMedias.AsNoTracking().FirstOrDefaultAsync(x => x.AppUserId == currentUserId.Value);
        if (media is null)
        {
            return NotFound();
        }

        var wantsCover = string.Equals(type, "cover", StringComparison.OrdinalIgnoreCase);
        if (wantsCover)
        {
            if (media.CoverBytes is not { Length: > 0 })
            {
                return NotFound();
            }

            return File(media.CoverBytes, SanitizeImageContentType(media.CoverContentType));
        }

        if (media.AvatarBytes is not { Length: > 0 })
        {
            return NotFound();
        }

        return File(media.AvatarBytes, SanitizeImageContentType(media.AvatarContentType));
    }

    private async Task SignInAsync(AppUser user, bool rememberMe)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new(ClaimTypes.Email, user.Email)
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);
        var props = new AuthenticationProperties
        {
            IsPersistent = rememberMe,
            ExpiresUtc = DateTimeOffset.UtcNow.AddDays(rememberMe ? 30 : 1)
        };

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, props);
    }

    private IActionResult RedirectToSafeReturn(string? returnUrl, string lang)
    {
        if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
        {
            return Redirect(returnUrl);
        }

        return RedirectToAction("Index", "Home", new { lang, kategori = MedyaKategori.Film });
    }

    private static string NormalizeLang(string? lang)
    {
        return string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "tr";
    }

    private int? GetCurrentUserId()
    {
        var raw = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return int.TryParse(raw, out var id) ? id : null;
    }

    private IActionResult RedirectBackOrProfile(string lang)
    {
        if (Request.Headers.TryGetValue("Referer", out StringValues referer) &&
            Uri.TryCreate(referer.ToString(), UriKind.Absolute, out var refererUri) &&
            string.Equals(refererUri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return Redirect(refererUri.PathAndQuery);
        }

        return RedirectToAction(nameof(Profile), new { lang });
    }

    private static async Task<(byte[] Bytes, string ContentType)?> ReadImageDataAsync(IFormFile file)
    {
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        var allowed = new HashSet<string> { ".jpg", ".jpeg", ".png", ".webp" };
        if (!allowed.Contains(ext))
        {
            return null;
        }

        if (file.Length > 8 * 1024 * 1024)
        {
            return null;
        }

        await using var stream = new MemoryStream();
        await file.CopyToAsync(stream);
        var bytes = stream.ToArray();

        // Dosyanin gercekten resim oldugunu icerigine bakarak dogrula (uzanti/ContentType taklit edilebilir)
        var detected = DetectImageType(bytes);
        if (detected is null)
        {
            return null;
        }

        return (bytes, detected);
    }

    private static string? DetectImageType(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
        {
            return "image/png";
        }

        if (b.Length >= 12 && b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 &&
            b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50)
        {
            return "image/webp";
        }

        return null;
    }

    private static string BuildProfileMediaUrl(int userId, string type, DateTime updatedAtUtc)
    {
        var safeType = string.Equals(type, "cover", StringComparison.OrdinalIgnoreCase) ? "cover" : "avatar";
        var version = new DateTimeOffset(updatedAtUtc).ToUnixTimeSeconds();
        return $"/Account/ProfileMedia?userId={userId}&type={safeType}&v={version}";
    }

    private static string SanitizeImageContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "image/jpeg";
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg",
            "image/jpg",
            "image/png",
            "image/webp"
        };

        return allowed.Contains(contentType) ? contentType : "image/jpeg";
    }

    private static string NormalizeUserName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var filtered = new string(value.Trim().Where(ch =>
            char.IsLetterOrDigit(ch) || ch == '_' || ch == '.').ToArray());
        return filtered.Length > 40 ? filtered[..40] : filtered;
    }

}

