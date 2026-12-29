using System.IO;
using System.Threading.RateLimiting;
using KategoriSecici.Data;
using KategoriSecici.Hubs;
using KategoriSecici.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Sunucu surumunu ele verme, istek boyutlarini sinirla (fotograf yukleme haric 2 MB yeter)
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
    options.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
});

// ---------------------------------------------------------------------
// Veritabani baglantisi
//   DATABASE_URL / NEON_DATABASE_URL varsa -> PostgreSQL (katalog + arama motoru aktif)
//   yoksa -> yerel SQLite dosyasi (sadece deneme; katalog kapali, canli arama kullanilir)
// ---------------------------------------------------------------------
var renderPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(renderPort))
{
    builder.WebHost.UseUrls($"http://*:{renderPort}");
}

var configuredConnection = builder.Configuration.GetConnectionString("DefaultConnection");
var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL") ?? Environment.GetEnvironmentVariable("NEON_DATABASE_URL");
var explicitDbPath = Environment.GetEnvironmentVariable("DATABASE_PATH");
var renderDiskPath = Environment.GetEnvironmentVariable("RENDER_DISK_PATH");
if (string.IsNullOrWhiteSpace(renderDiskPath) && !string.IsNullOrWhiteSpace(renderPort))
{
    renderDiskPath = "/var/data";
}

var usePostgres = !string.IsNullOrWhiteSpace(databaseUrl) ||
                  (!string.IsNullOrWhiteSpace(configuredConnection) &&
                   (configuredConnection.Contains("Host=", StringComparison.OrdinalIgnoreCase) ||
                    configuredConnection.StartsWith("postgres", StringComparison.OrdinalIgnoreCase)));

string connectionString;
if (usePostgres)
{
    connectionString = NormalizePostgresConnectionString(databaseUrl ?? configuredConnection ?? string.Empty);
}
else if (!string.IsNullOrWhiteSpace(explicitDbPath))
{
    var dir = Path.GetDirectoryName(explicitDbPath);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }
    connectionString = $"Data Source={explicitDbPath}";
}
else if (!string.IsNullOrWhiteSpace(renderDiskPath))
{
    Directory.CreateDirectory(renderDiskPath);
    var diskDbPath = Path.Combine(renderDiskPath, "kategorisecici.db");
    if (!File.Exists(diskDbPath))
    {
        var legacyDbPath = Path.Combine(builder.Environment.ContentRootPath, "kategorisecici.db");
        if (File.Exists(legacyDbPath))
        {
            File.Copy(legacyDbPath, diskDbPath, overwrite: false);
        }
    }
    connectionString = $"Data Source={diskDbPath}";
}
else if (!string.IsNullOrWhiteSpace(configuredConnection))
{
    connectionString = configuredConnection;
}
else
{
    connectionString = $"Data Source={Path.Combine(builder.Environment.ContentRootPath, "kategorisecici.db")}";
}

// ---------------------------------------------------------------------
// Servisler
// ---------------------------------------------------------------------
builder.Services.AddControllersWithViews();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("translate", c => c.Timeout = TimeSpan.FromSeconds(5));
builder.Services.AddDbContext<AppDbContext>(options =>
{
    if (usePostgres)
    {
        options.UseNpgsql(connectionString);
    }
    else
    {
        options.UseSqlite(connectionString);
    }
});
builder.Services.AddScoped<PasswordHasher<KategoriSecici.Models.AppUser>>();
builder.Services.AddScoped<TranslationService>();
builder.Services.AddScoped<LiveCatalogService>();
builder.Services.AddScoped<CatalogService>();
builder.Services.AddScoped<HomeFeedService>();

// Sohbet: gercek zamanli mesajlar + sesli/goruntulu arama sinyalleri
builder.Services.AddSingleton<PresenceTracker>();
builder.Services.AddSingleton<CallManager>();
builder.Services.AddSingleton<ChatRateLimiter>();
builder.Services.AddSingleton<TurnCredentials>();
builder.Services.AddSingleton<LiveKitService>();
builder.Services.AddScoped<NavAvatarService>();
builder.Services.AddSingleton<FuzzyTitleIndex>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FuzzyTitleIndex>());
builder.Services.AddHttpClient("livekit", c => c.Timeout = TimeSpan.FromSeconds(3));
builder.Services.AddScoped<ChatService>();
builder.Services.AddSignalR(options =>
{
    options.MaximumReceiveMessageSize = 96 * 1024;   // en buyuk WebRTC sinyali ~64 KB
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(40);
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.MaximumParallelInvocationsPerClient = 2;
    options.EnableDetailedErrors = false;
});

// CSRF korumasi: form ve fetch isteklerinde jeton zorunlu; cerez sadece HTTPS'te, baska siteden gonderilmez
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});

// Render/Neon gibi bir proxy arkasinda calisirken gercek IP ve https bilgisini al.
// (Eski surumde Google girisinde redirect_uri "http://" olarak gidiyordu.)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// Kaba kuvvet / spam korumasi
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (ctx, ct) =>
    {
        var res = ctx.HttpContext.Response;
        res.Headers.RetryAfter = "60";
        var wantsJson = ctx.HttpContext.Request.Headers.Accept.ToString().Contains("json") ||
                        ctx.HttpContext.Request.Headers.ContainsKey("RequestVerificationToken");
        if (wantsJson)
        {
            await res.WriteAsJsonAsync(new { error = "Cok fazla istek. Biraz bekleyip tekrar dene.", message = "Cok fazla istek. Biraz bekleyip tekrar dene." }, ct);
        }
        else
        {
            res.ContentType = "text/html; charset=utf-8";
            await res.WriteAsync("<!doctype html><meta charset=utf-8><title>Watchly</title><body style=\"font-family:sans-serif;background:#0b0f19;color:#fff;display:grid;place-items:center;height:100vh;margin:0\"><div style=\"text-align:center\"><h1>Biraz yavas &#128578;</h1><p>Cok fazla deneme yapildi. 1 dakika sonra tekrar dene.</p><a style=\"color:#f87171\" href=\"javascript:history.back()\">Geri don</a></div>", ct);
        }
    };

    static string ClientKey(HttpContext ctx) =>
        ctx.User.Identity?.IsAuthenticated == true
            ? "u:" + (ctx.User.Identity.Name ?? string.Empty)
            : "ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown");

    // Giris / kayit: dakikada 10 deneme
    options.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
        "ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    // Mesaj gonderme / arkadas ekleme: dakikada 40 (spam korumasi)
    options.AddPolicy("social", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ClientKey(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 40, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

    // Arama kutusu: dakikada 120 istek (yazarken her harf bir istek)
    options.AddPolicy("search", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ClientKey(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultAuthenticateScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/Login";
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

        // API/fetch istekleri yonlendirme yerine duz 401/403 alsin
        static bool IsApi(HttpRequest r) =>
            r.Path.StartsWithSegments("/Sohbet/Api") || r.Path.StartsWithSegments("/hubs") ||
            r.Headers.Accept.ToString().Contains("application/json") ||
            r.Headers.ContainsKey("RequestVerificationToken");
        options.Events.OnRedirectToLogin = ctx =>
        {
            if (IsApi(ctx.Request)) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; }
            else { ctx.Response.Redirect(ctx.RedirectUri); }
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (IsApi(ctx.Request)) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; }
            else { ctx.Response.Redirect(ctx.RedirectUri); }
            return Task.CompletedTask;
        };
    });

// Giris sadece kullanici adi + sifre ile (Google girisi kaldirildi).
builder.Services.AddAuthorization();

// Oturum anahtarlari: PostgreSQL varsa veritabaninda (sunucu yeniden baslasa da kullanicilar cikis yapmaz),
// yoksa eskisi gibi diskte.
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("KategoriSecici");
if (usePostgres)
{
    builder.Services.AddOptions<KeyManagementOptions>()
        .Configure<IServiceScopeFactory>((options, scopeFactory) => options.XmlRepository = new DbXmlRepository(scopeFactory));
}
else
{
    var keyStorePath = Path.Combine(builder.Environment.ContentRootPath, ".keys");
    if (!string.IsNullOrWhiteSpace(renderDiskPath))
    {
        keyStorePath = Path.Combine(renderDiskPath, "keys");
    }
    Directory.CreateDirectory(keyStorePath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyStorePath));
}

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseInitializer");
    DatabaseInitializer.Initialize(db, logger);
}

app.UseForwardedHeaders();

// Guvenlik basliklari (tiklama tuzagi, icerik turu tahmini, izinler...)
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "SAMEORIGIN";   // sadece kendi sayfamiz cerceveye alabilir (arama surerken gezinme)
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    h["Cross-Origin-Opener-Policy"] = "same-origin";
    // Kamera/mikrofon/ekran paylasimi sadece bu site icin (sohbet aramalari)
    h["Permissions-Policy"] = "camera=(self), microphone=(self), display-capture=(self), geolocation=(), payment=(), usb=()";
    if (!h.ContainsKey("Content-Security-Policy"))
    {
        // Yerel gelistirmede LiveKit ws://localhost:7880 uzerinden calisir
        var devConnect = app.Environment.IsDevelopment() || ctx.Request.Host.Host is "localhost" or "127.0.0.1" ? " ws://localhost:7880" : "";
        h["Content-Security-Policy"] =
            "default-src 'self'; " +
            "script-src 'self' 'unsafe-inline'; " +
            "style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data: blob: https:; " +
            "media-src 'self' blob: https:; " +
            "font-src 'self' data:; " +
            "connect-src 'self' wss: https:" + devConnect + "; " +
            "worker-src 'self' blob:; " +
            "frame-src 'self' https://www.youtube.com https://www.youtube-nocookie.com https://www.dailymotion.com https://geo.dailymotion.com https://player.vimeo.com; " +
            "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'self'";
    }

    await next();
});

// Sohbet baglantisi (WebSocket) baska bir siteden acilamasin (Cross-Site WebSocket Hijacking)
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/hubs"))
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) &&
            (!Uri.TryCreate(origin, UriKind.Absolute, out var o) ||
             !string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }

    await next();
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseResponseCompression();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // asp-append-version kullanilan dosyalar ve kutuphaneler uzun sure onbellekte kalabilir
        if (ctx.Context.Request.Query.ContainsKey("v") || ctx.Context.Request.Path.StartsWithSegments("/lib"))
        {
            ctx.Context.Response.Headers.CacheControl = "public,max-age=2592000";
        }
    }
});

app.UseRouting();

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapHub<ChatHub>("/hubs/sohbet");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Anasayfa}/{id?}");

app.Run();

static string NormalizePostgresConnectionString(string raw)
{
    if (string.IsNullOrWhiteSpace(raw))
    {
        throw new InvalidOperationException("PostgreSQL connection string is empty.");
    }

    if (raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
        raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(raw);
        var userInfo = uri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(userInfo[0]);
        var pass = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;
        var db = uri.AbsolutePath.Trim('/');

        var sslMode = "Require";
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var item in query)
        {
            var kv = item.Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0], "sslmode", StringComparison.OrdinalIgnoreCase))
            {
                sslMode = kv[1];
            }
        }

        var port = uri.Port > 0 ? uri.Port : 5432;
        return $"Host={uri.Host};Port={port};Database={db};Username={user};Password={pass};SSL Mode={sslMode};Trust Server Certificate=true";
    }

    return raw;
}
