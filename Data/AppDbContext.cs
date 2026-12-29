using KategoriSecici.Models;
using Microsoft.EntityFrameworkCore;

namespace KategoriSecici.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    // Kullanici tarafi (eski tablolar, isimleri degismedi)
    public DbSet<MedyaOgesi> MedyaOgeleri => Set<MedyaOgesi>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<AppUserMedia> AppUserMedias => Set<AppUserMedia>();

    // Sosyal: arkadaslik + mesajlasma
    public DbSet<Friendship> Friendships => Set<Friendship>();
    public DbSet<DirectMessage> DirectMessages => Set<DirectMessage>();

    // Sohbet (Discord benzeri): odalar, uyeler, mesajlar, fotograflar
    public DbSet<ChatConversation> ChatConversations => Set<ChatConversation>();
    public DbSet<ChatMember> ChatMembers => Set<ChatMember>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<ChatAttachment> ChatAttachments => Set<ChatAttachment>();

    // Katalog (dunyadaki butun eserler)
    public DbSet<CatalogItem> CatalogItems => Set<CatalogItem>();
    public DbSet<CatalogTitle> CatalogTitles => Set<CatalogTitle>();
    public DbSet<CatalogExternalId> CatalogExternalIds => Set<CatalogExternalId>();

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AppUser>(entity =>
        {
            entity.HasIndex(x => x.UserName).IsUnique();
            entity.HasIndex(x => x.Email).IsUnique();
        });

        modelBuilder.Entity<AppUserMedia>(entity =>
        {
            entity.HasKey(x => x.AppUserId);
            entity.Property(x => x.AvatarContentType).HasMaxLength(120);
            entity.Property(x => x.CoverContentType).HasMaxLength(120);
        });

        modelBuilder.Entity<Friendship>(entity =>
        {
            entity.HasIndex(x => new { x.RequesterId, x.AddresseeId }).IsUnique();
            entity.HasIndex(x => x.AddresseeId);
        });

        modelBuilder.Entity<DirectMessage>(entity =>
        {
            entity.HasIndex(x => new { x.SenderId, x.ReceiverId, x.Id });
            entity.HasIndex(x => new { x.ReceiverId, x.ReadAt });
        });

        modelBuilder.Entity<ChatConversation>(entity =>
        {
            entity.HasIndex(x => x.DmKey).IsUnique();
        });

        modelBuilder.Entity<ChatMember>(entity =>
        {
            entity.HasIndex(x => new { x.ConversationId, x.UserId }).IsUnique();
            entity.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.HasIndex(x => new { x.ConversationId, x.Id });
        });

        modelBuilder.Entity<ChatAttachment>(entity =>
        {
            entity.HasIndex(x => x.ConversationId);
        });

        modelBuilder.Entity<MedyaOgesi>(entity =>
        {
            entity.HasIndex(x => new { x.AppUserId, x.Kategori });
            entity.HasIndex(x => x.CatalogItemId);
        });

        // --- Katalog tablolari: isimler Data/Sql/schema.sql ile birebir ayni ---
        modelBuilder.Entity<CatalogItem>(e =>
        {
            e.ToTable("catalog_items");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Kategori).HasColumnName("kategori").HasConversion<short>();
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(500);
            e.Property(x => x.OriginalTitle).HasColumnName("original_title").HasMaxLength(500);
            e.Property(x => x.TitleTr).HasColumnName("title_tr").HasMaxLength(500);
            e.Property(x => x.Year).HasColumnName("year");
            e.Property(x => x.ReleaseDate).HasColumnName("release_date");
            e.Property(x => x.PosterUrl).HasColumnName("poster_url").HasMaxLength(600);
            e.Property(x => x.BackdropUrl).HasColumnName("backdrop_url").HasMaxLength(600);
            e.Property(x => x.Genres).HasColumnName("genres").HasMaxLength(500);
            e.Property(x => x.Overview).HasColumnName("overview");
            e.Property(x => x.OverviewTr).HasColumnName("overview_tr");
            e.Property(x => x.Score).HasColumnName("score");
            e.Property(x => x.ScoreCount).HasColumnName("score_count");
            e.Property(x => x.Popularity).HasColumnName("popularity");
            e.Property(x => x.Trending).HasColumnName("trending");
            e.Property(x => x.Price).HasColumnName("price").HasMaxLength(80);
            e.Property(x => x.Creators).HasColumnName("creators").HasMaxLength(500);
            e.Property(x => x.CastText).HasColumnName("cast_text").HasMaxLength(1000);
            e.Property(x => x.TrailerUrl).HasColumnName("trailer_url").HasMaxLength(600);
            e.Property(x => x.IsAdult).HasColumnName("is_adult");
            e.Property(x => x.PrimarySource).HasColumnName("primary_source").HasMaxLength(30);
            e.Property(x => x.PrimarySourceId).HasColumnName("primary_source_id").HasMaxLength(120);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => new { x.PrimarySource, x.PrimarySourceId }).IsUnique();
        });

        modelBuilder.Entity<CatalogTitle>(e =>
        {
            e.ToTable("catalog_titles");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ItemId).HasColumnName("item_id");
            e.Property(x => x.Kategori).HasColumnName("kategori").HasConversion<short>();
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(500);
            e.Property(x => x.Lang).HasColumnName("lang").HasMaxLength(12);
            e.Property(x => x.Norm).HasColumnName("norm").HasMaxLength(500);
            e.Property(x => x.Popularity).HasColumnName("popularity");
            e.Property(x => x.IsAdult).HasColumnName("is_adult");
            e.HasIndex(x => new { x.ItemId, x.Norm }).IsUnique();
            e.HasIndex(x => new { x.Kategori, x.Norm });
        });

        modelBuilder.Entity<CatalogExternalId>(e =>
        {
            e.ToTable("catalog_external_ids");
            e.HasKey(x => new { x.Source, x.ExternalId });
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(30);
            e.Property(x => x.ExternalId).HasColumnName("external_id").HasMaxLength(120);
            e.Property(x => x.ItemId).HasColumnName("item_id");
            e.HasIndex(x => x.ItemId);
        });

        modelBuilder.Entity<DataProtectionKey>(e =>
        {
            e.ToTable("data_protection_keys");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.FriendlyName).HasColumnName("friendly_name").HasMaxLength(200);
            e.Property(x => x.Xml).HasColumnName("xml");
        });
    }
}
