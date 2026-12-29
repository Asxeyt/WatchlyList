using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Data;

/// <summary>
/// Uygulama acilirken veritabanini hazirlar.
///  - PostgreSQL: Data/Sql/schema.sql dosyasini calistirir (idempotent; eski veriyi korur,
///    eksik tablo/kolon/indeksleri ve katalog + arama fonksiyonlarini ekler).
///  - SQLite (sadece yerel deneme): eski davranis (EnsureCreated + eksik kolon duzeltmeleri).
///    Katalog/arama motoru SQLite'ta calismaz; o modda canli API aramasi kullanilir.
/// </summary>
public static class DatabaseInitializer
{
    public static void Initialize(AppDbContext db, ILogger logger)
    {
        if (db.Database.IsNpgsql())
        {
            ApplyPostgresSchema(db, logger);
            return;
        }

        db.Database.EnsureCreated();
        if (db.Database.IsSqlite())
        {
            ApplySqliteLegacyFixes(db);
        }
    }

    public static string ReadSchemaSql()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().First(n => n.EndsWith("schema.sql", StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void ApplyPostgresSchema(AppDbContext db, ILogger logger)
    {
        var sql = ReadSchemaSql();
        var conn = db.Database.GetDbConnection();
        var opened = false;
        if (conn.State != System.Data.ConnectionState.Open)
        {
            conn.Open();
            opened = true;
        }

        string? Scalar(string text, string? param = null)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = text;
            cmd.CommandTimeout = 600;
            if (param is not null)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "p";
                p.Value = param;
                cmd.Parameters.Add(p);
            }

            return cmd.ExecuteScalar()?.ToString();
        }

        // Sema degismediyse hic dokunma: CREATE INDEX IF NOT EXISTS bile tabloyu kilitlemek ister ve
        // katalog ice aktarici calisirken site acilamaz.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sql)));
        try
        {
            if (Scalar("SELECT to_regclass('schema_state')::text") is { Length: > 0 }
                && Scalar("SELECT hash FROM schema_state WHERE id = 1") == hash)
            {
                logger.LogInformation("PostgreSQL semasi guncel.");
                return;
            }

            var existing = Scalar("SELECT to_regclass('catalog_items')::text") is { Length: > 0 };
            try
            {
                if (existing)
                {
                    Scalar("SET lock_timeout = '15s'");
                }

                // Birden fazla sunucu ayni anda acilirsa semayi ayni anda kurmaya calismasinlar
                Scalar("SELECT pg_advisory_lock(72311001)");
                Scalar(sql);
                Scalar("CREATE TABLE IF NOT EXISTS schema_state (id integer PRIMARY KEY, hash text NOT NULL)");
                Scalar("INSERT INTO schema_state (id, hash) VALUES (1, @p) ON CONFLICT (id) DO UPDATE SET hash = excluded.hash", hash);
                Scalar("SELECT pg_advisory_unlock(72311001)");
                Scalar("SET lock_timeout = 0");
                logger.LogInformation("PostgreSQL semasi hazir (katalog + arama motoru).");
            }
            catch (System.Data.Common.DbException ex) when (existing && ex.SqlState == "55P03")
            {
                // Tablo baska bir islemde kilitli: site kapali kalmasin, mevcut semayla devam (sonraki acilista tekrar denenir)
                logger.LogWarning("Sema guncellemesi ertelendi: tablolar kilitli (ice aktarma suruyor olabilir).");
            }
        }
        finally
        {
            if (opened)
            {
                conn.Close();
            }
        }
    }

    private static void ApplySqliteLegacyFixes(AppDbContext db)
    {
        var dbConnection = db.Database.GetDbConnection();
        dbConnection.Open();

        using var cmd = dbConnection.CreateCommand();
        cmd.CommandText = "PRAGMA table_info('MedyaOgeleri');";
        var hasIzlendi = false;
        var hasAppUserId = false;
        var hasPosterUrl = false;
        var hasTur = false;
        var hasKonu = false;
        var hasPuan = false;
        var hasFiyat = false;
        var hasDegerlendirmeSeviyesi = false;
        var hasCatalogItemId = false;
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                if (string.Equals(reader["name"]?.ToString(), "Izlendi", StringComparison.OrdinalIgnoreCase))
                {
                    hasIzlendi = true;
                }

                if (string.Equals(reader["name"]?.ToString(), "AppUserId", StringComparison.OrdinalIgnoreCase))
                {
                    hasAppUserId = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "PosterUrl", StringComparison.OrdinalIgnoreCase))
                {
                    hasPosterUrl = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "Tur", StringComparison.OrdinalIgnoreCase))
                {
                    hasTur = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "Konu", StringComparison.OrdinalIgnoreCase))
                {
                    hasKonu = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "Puan", StringComparison.OrdinalIgnoreCase))
                {
                    hasPuan = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "Fiyat", StringComparison.OrdinalIgnoreCase))
                {
                    hasFiyat = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "DegerlendirmeSeviyesi", StringComparison.OrdinalIgnoreCase))
                {
                    hasDegerlendirmeSeviyesi = true;
                }
                if (string.Equals(reader["name"]?.ToString(), "CatalogItemId", StringComparison.OrdinalIgnoreCase))
                {
                    hasCatalogItemId = true;
                }
            }
        }

        if (!hasIzlendi)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN Izlendi INTEGER NOT NULL DEFAULT 0;");
        }

        if (!hasAppUserId)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN AppUserId INTEGER NULL;");
        }
        if (!hasPosterUrl)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN PosterUrl TEXT NULL;");
        }
        if (!hasTur)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN Tur TEXT NULL;");
        }
        if (!hasKonu)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN Konu TEXT NULL;");
        }
        if (!hasPuan)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN Puan TEXT NULL;");
        }
        if (!hasFiyat)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN Fiyat TEXT NULL;");
        }
        if (!hasDegerlendirmeSeviyesi)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN DegerlendirmeSeviyesi INTEGER NULL;");
        }
        if (!hasCatalogItemId)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE MedyaOgeleri ADD COLUMN CatalogItemId INTEGER NULL;");
        }

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS AppUsers (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserName TEXT NOT NULL DEFAULT '',
                Email TEXT NOT NULL,
                DisplayName TEXT NULL,
                PasswordHash TEXT NULL,
                EmailVerified INTEGER NOT NULL DEFAULT 0,
                EmailVerificationToken TEXT NULL,
                EmailVerificationExpiresAt TEXT NULL,
                AuthProvider TEXT NOT NULL DEFAULT 'local',
                GoogleSubject TEXT NULL,
                CoverImagePath TEXT NULL,
                AvatarImagePath TEXT NULL,
                AvatarZoom REAL NOT NULL DEFAULT 1.0,
                AvatarPosX INTEGER NOT NULL DEFAULT 50,
                AvatarPosY INTEGER NOT NULL DEFAULT 50,
                CreatedAt TEXT NOT NULL
            );
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS AppUserMedias (
                AppUserId INTEGER PRIMARY KEY,
                AvatarBytes BLOB NULL,
                AvatarContentType TEXT NULL,
                CoverBytes BLOB NULL,
                CoverContentType TEXT NULL,
                UpdatedAt TEXT NOT NULL,
                FOREIGN KEY (AppUserId) REFERENCES AppUsers(Id) ON DELETE CASCADE
            );
            """);

        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_AppUsers_Email ON AppUsers (Email);");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_AppUsers_UserName ON AppUsers (UserName);");

        using var userCmd = dbConnection.CreateCommand();
        userCmd.CommandText = "PRAGMA table_info('AppUsers');";
        var hasUserName = false;
        var hasEmailVerified = false;
        var hasEmailVerificationToken = false;
        var hasEmailVerificationExpiresAt = false;
        var hasCoverImagePath = false;
        var hasAvatarImagePath = false;
        var hasAvatarZoom = false;
        var hasAvatarPosX = false;
        var hasAvatarPosY = false;
        using (var userReader = userCmd.ExecuteReader())
        {
            while (userReader.Read())
            {
                var col = userReader["name"]?.ToString();
                if (string.Equals(col, "UserName", StringComparison.OrdinalIgnoreCase))
                {
                    hasUserName = true;
                }
                if (string.Equals(col, "EmailVerified", StringComparison.OrdinalIgnoreCase))
                {
                    hasEmailVerified = true;
                }
                if (string.Equals(col, "EmailVerificationToken", StringComparison.OrdinalIgnoreCase))
                {
                    hasEmailVerificationToken = true;
                }
                if (string.Equals(col, "EmailVerificationExpiresAt", StringComparison.OrdinalIgnoreCase))
                {
                    hasEmailVerificationExpiresAt = true;
                }
                if (string.Equals(col, "CoverImagePath", StringComparison.OrdinalIgnoreCase))
                {
                    hasCoverImagePath = true;
                }
                if (string.Equals(col, "AvatarImagePath", StringComparison.OrdinalIgnoreCase))
                {
                    hasAvatarImagePath = true;
                }
                if (string.Equals(col, "AvatarZoom", StringComparison.OrdinalIgnoreCase))
                {
                    hasAvatarZoom = true;
                }
                if (string.Equals(col, "AvatarPosX", StringComparison.OrdinalIgnoreCase))
                {
                    hasAvatarPosX = true;
                }
                if (string.Equals(col, "AvatarPosY", StringComparison.OrdinalIgnoreCase))
                {
                    hasAvatarPosY = true;
                }
            }
        }

        if (!hasUserName)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN UserName TEXT NULL;");
        }
        if (!hasEmailVerified)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN EmailVerified INTEGER NOT NULL DEFAULT 0;");
        }
        if (!hasEmailVerificationToken)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN EmailVerificationToken TEXT NULL;");
        }
        if (!hasEmailVerificationExpiresAt)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN EmailVerificationExpiresAt TEXT NULL;");
        }
        if (!hasCoverImagePath)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN CoverImagePath TEXT NULL;");
        }
        if (!hasAvatarImagePath)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN AvatarImagePath TEXT NULL;");
        }
        if (!hasAvatarZoom)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN AvatarZoom REAL NOT NULL DEFAULT 1.0;");
        }
        if (!hasAvatarPosX)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN AvatarPosX INTEGER NOT NULL DEFAULT 50;");
        }
        if (!hasAvatarPosY)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN AvatarPosY INTEGER NOT NULL DEFAULT 50;");
        }

        using (var bioCmd = dbConnection.CreateCommand())
        {
            bioCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AppUsers') WHERE name = 'Bio';";
            if (Convert.ToInt64(bioCmd.ExecuteScalar()) == 0)
            {
                db.Database.ExecuteSqlRaw("ALTER TABLE AppUsers ADD COLUMN Bio TEXT NULL;");
            }
        }

        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS Friendships (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                RequesterId INTEGER NOT NULL REFERENCES AppUsers(Id) ON DELETE CASCADE,
                AddresseeId INTEGER NOT NULL REFERENCES AppUsers(Id) ON DELETE CASCADE,
                Status INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                RespondedAt TEXT NULL
            );
            """);
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_Friendships_RequesterId_AddresseeId ON Friendships (RequesterId, AddresseeId);");
        // Sohbet tablolari (SQLite yerel deneme modu)
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS ChatConversations (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, IsGroup INTEGER NOT NULL DEFAULT 0, Name TEXT NULL, DmKey TEXT NULL,
                CreatedById INTEGER NOT NULL, CreatedAt TEXT NOT NULL, LastMessageAt TEXT NOT NULL);
            """);
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_ChatConversations_DmKey ON ChatConversations (DmKey);");
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS ChatMembers (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, ConversationId INTEGER NOT NULL, UserId INTEGER NOT NULL,
                JoinedAt TEXT NOT NULL, LastReadMessageId INTEGER NOT NULL DEFAULT 0);
            """);
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_ChatMembers_ConversationId_UserId ON ChatMembers (ConversationId, UserId);");
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS ChatMessages (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, ConversationId INTEGER NOT NULL, SenderId INTEGER NOT NULL,
                Body TEXT NOT NULL DEFAULT '', Kind INTEGER NOT NULL DEFAULT 0, AttachmentId TEXT NULL,
                CreatedAt TEXT NOT NULL, EditedAt TEXT NULL, DeletedAt TEXT NULL);
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS ChatAttachments (
                Id TEXT PRIMARY KEY, ConversationId INTEGER NOT NULL, UploaderId INTEGER NOT NULL, ContentType TEXT NOT NULL,
                Width INTEGER NOT NULL DEFAULT 0, Height INTEGER NOT NULL DEFAULT 0, Size INTEGER NOT NULL DEFAULT 0,
                Bytes BLOB NOT NULL, CreatedAt TEXT NOT NULL);
            """);
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_Friendships_AddresseeId ON Friendships (AddresseeId);");
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS DirectMessages (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SenderId INTEGER NOT NULL REFERENCES AppUsers(Id) ON DELETE CASCADE,
                ReceiverId INTEGER NOT NULL REFERENCES AppUsers(Id) ON DELETE CASCADE,
                Body TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                ReadAt TEXT NULL
            );
            """);
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_DirectMessages_SenderId_ReceiverId_Id ON DirectMessages (SenderId, ReceiverId, Id);");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_DirectMessages_ReceiverId_ReadAt ON DirectMessages (ReceiverId, ReadAt);");

        var users = db.AppUsers.OrderBy(x => x.Id).ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in users)
        {
            var baseName = string.IsNullOrWhiteSpace(u.UserName)
                ? (string.IsNullOrWhiteSpace(u.DisplayName) ? u.Email.Split('@')[0] : u.DisplayName)
                : u.UserName;

            var normalized = new string(baseName.Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '.').ToArray());
            if (string.IsNullOrWhiteSpace(normalized))
            {
                normalized = "kullanici";
            }

            if (normalized.Length > 40)
            {
                normalized = normalized[..40];
            }

            var unique = normalized;
            var i = 1;
            while (used.Contains(unique))
            {
                unique = normalized;
                var suffix = i.ToString();
                if (unique.Length + suffix.Length > 40)
                {
                    unique = unique[..(40 - suffix.Length)];
                }
                unique += suffix;
                i++;
            }

            used.Add(unique);
            u.UserName = unique;
            u.DisplayName = unique; // gorunen ad = kullanici adi
            if (u.AuthProvider == "google")
            {
                u.EmailVerified = true;
            }
        }

        db.SaveChanges();
    }
}
