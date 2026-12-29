#!/usr/bin/env php
<?php
declare(strict_types=1);

/**
 * Watchly katalog ice aktarici
 * ============================
 * Dunyadaki eserleri (film, dizi, anime, manga, webtoon, kitap, oyun, cizgi roman, cizgi film)
 * buyuk acik veritabanlarindan Watchly'nin PostgreSQL katalogunda toplar.
 *
 * Kullanim:   php watchly-import.php <komut> [--secenek=deger ...]
 * Yardim:     php watchly-import.php help
 *
 * Ortam degiskenleri (.env dosyasina da yazabilirsiniz):
 *   DATABASE_URL         postgres://kullanici:sifre@host:5432/veritabani   (zorunlu)
 *   TMDB_API_KEY         veya TMDB_READ_TOKEN  (film/dizi/cizgi film)
 *   IGDB_CLIENT_ID, IGDB_CLIENT_SECRET          (oyunlar)
 *   COMICVINE_API_KEY                           (cizgi romanlar)
 */

use Watchly\Importer\Db;
use Watchly\Importer\Log;
use Watchly\Importer\Sources\AniList;
use Watchly\Importer\Sources\ComicVine;
use Watchly\Importer\Sources\Igdb;
use Watchly\Importer\Sources\OpenLibrary;
use Watchly\Importer\Sources\Tmdb;

if (PHP_VERSION_ID < 80100) {
    fwrite(STDERR, "PHP 8.1 veya ustu gerekli.\n");
    exit(1);
}
foreach (['curl', 'pdo_pgsql', 'zlib', 'mbstring', 'json'] as $ext) {
    if (!extension_loaded($ext)) {
        fwrite(STDERR, "PHP eklentisi eksik: $ext\n");
        exit(1);
    }
}

spl_autoload_register(function (string $class) {
    $prefix = 'Watchly\\Importer\\';
    if (str_starts_with($class, $prefix)) {
        $path = __DIR__ . '/src/' . str_replace('\\', '/', substr($class, strlen($prefix))) . '.php';
        if (is_file($path)) {
            require $path;
        }
    }
});

// .env dosyasi (varsa)
foreach ([__DIR__ . '/.env', getcwd() . '/.env'] as $envFile) {
    if (is_file($envFile)) {
        foreach (file($envFile, FILE_IGNORE_NEW_LINES | FILE_SKIP_EMPTY_LINES) as $line) {
            if (str_starts_with(trim($line), '#') || !str_contains($line, '=')) {
                continue;
            }
            [$k, $v] = array_map('trim', explode('=', $line, 2));
            if (getenv($k) === false) {
                putenv("$k=" . trim($v, "\"'"));
            }
        }
        break;
    }
}

set_time_limit(0);
ini_set('memory_limit', getenv('WATCHLY_MEMORY_LIMIT') ?: '2G');

$command = $argv[1] ?? 'help';
$opt = [];
foreach (array_slice($argv, 2) as $arg) {
    if (preg_match('/^--([a-z0-9-]+)(?:=(.*))?$/i', $arg, $m)) {
        $opt[strtolower($m[1])] = $m[2] ?? true;
    }
}
if (!empty($opt['quiet'])) {
    Log::$quiet = true;
}

$help = <<<TXT
Watchly katalog ice aktarici

KOMUTLAR
  stats                       Katalogda kategori basina kac eser var
  schema                      Veritabani semasini kur/guncelle (web sitesi de acilista yapar)

  anilist:anime               Butun anime'ler (MAL kimlikleriyle)            ~20 bin,  anahtar gerekmez
  anilist:manga               Butun manga + manhwa/webtoon + light novel     ~110 bin, anahtar gerekmez
  anilist:trending            Haftanin populer anime/manga'lari (anasayfa)

  tmdb:movies                 Butun filmler + animasyon filmleri             ~1 milyon, TMDB_API_KEY
  tmdb:tv                     Butun diziler + cizgi diziler                  ~180 bin,  TMDB_API_KEY
  tmdb:trending               Haftanin populer film/dizileri (anasayfa)
  tmdb:changes                Son gunlerde degisen film/dizileri guncelle (--days=1..14)

  igdb:games                  Butun oyunlar                                  ~300 bin, IGDB_CLIENT_ID/SECRET
  comicvine:volumes           Cizgi roman serileri (yavas: ~10 saat)          ~170 bin, COMICVINE_API_KEY

  openlibrary:popularity      Kitap populerligi (--reading-log=DOSYA --ratings=DOSYA)
  openlibrary:works           Kitaplar (--works=DOSYA [--authors=DOSYA] [--min-readers=1])
  openlibrary:cleanup         Gecici Open Library tablolarini sil

ORTAK SECENEKLER
  --reset                     Bastan basla (kaldigi yeri unut)
  --limit=N                   En fazla N kayit (deneme icin)
  --pages=N                   En fazla N sayfa (AniList / ComicVine)
  --rps=N                     Saniyedeki istek siniri
  --concurrency=N             Paralel istek sayisi (TMDB, varsayilan 8)
  --min-popularity=X          TMDB: populerligi X'in altindakileri atla (hizli baslangic icin 2-5 deneyin)
  --keep-no-poster            Posteri olmayan eserleri de al
  --include-anime             TMDB: Japon animasyonlarini da al (varsayilan: AniList'ten gelir)
  --no-adult                  +18 icerikleri alma (varsayilan: alinir, anasayfada gizli, aramada gorunur)

ORNEK (hizli baslangic, ~1-2 saat):
  php watchly-import.php anilist:anime
  php watchly-import.php anilist:manga
  php watchly-import.php tmdb:movies --min-popularity=2
  php watchly-import.php tmdb:tv --min-popularity=2
  php watchly-import.php igdb:games
  php watchly-import.php tmdb:trending && php watchly-import.php anilist:trending

TXT;

if (in_array($command, ['help', '-h', '--help'], true)) {
    echo $help;
    exit(0);
}

$dbUrl = getenv('DATABASE_URL') ?: (getenv('NEON_DATABASE_URL') ?: '');
if ($dbUrl === '') {
    fwrite(STDERR, "DATABASE_URL ortam degiskeni gerekli. Ornek:\n  DATABASE_URL=postgres://watchly:watchly@localhost:5432/watchly php watchly-import.php stats\n");
    exit(1);
}

try {
    $db = new Db($dbUrl);

    switch ($command) {
        case 'schema':
            $sqlFile = __DIR__ . '/../Data/Sql/schema.sql';
            $db->pdo->exec((string)file_get_contents($sqlFile));
            Log::info('Sema hazir.');
            break;

        case 'stats':
            $names = [1 => 'Anime', 2 => 'Manga', 3 => 'Kitap', 4 => 'Dizi', 5 => 'Film', 6 => 'Oyun', 7 => 'Cizgi Film', 8 => 'Cizgi Roman', 9 => 'Webtoon'];
            $total = 0;
            printf("%-12s %12s %12s  %s\n", 'Kategori', 'Eser', 'Posterli', 'Son guncelleme');
            foreach ($db->stats() as $r) {
                $total += (int)$r['eser'];
                printf("%-12s %12s %12s  %s\n", $names[(int)$r['kategori']] ?? $r['kategori'], number_format((int)$r['eser']), number_format((int)$r['posterli']), $r['son_guncelleme']);
            }
            printf("%-12s %12s\n", 'TOPLAM', number_format($total));
            foreach ($db->pdo->query('SELECT job, cursor, info, updated_at FROM import_state ORDER BY job') as $s) {
                printf("  is: %-22s devam noktasi: %-12s %s  (%s)\n", $s['job'], $s['cursor'], $s['info'], $s['updated_at']);
            }
            $size = $db->pdo->query("SELECT pg_size_pretty(pg_database_size(current_database()))")->fetchColumn();
            echo "Veritabani boyutu: $size\n";
            break;

        case 'anilist:anime':
            (new AniList($db, $opt))->importAll('ANIME');
            break;
        case 'anilist:manga':
            (new AniList($db, $opt))->importAll('MANGA');
            break;
        case 'anilist:trending':
            (new AniList($db, $opt))->importTrending();
            break;

        case 'tmdb:movies':
            (new Tmdb($db, $opt))->importAll('movie');
            break;
        case 'tmdb:tv':
            (new Tmdb($db, $opt))->importAll('tv');
            break;
        case 'tmdb:trending':
            (new Tmdb($db, $opt))->importTrending();
            break;
        case 'tmdb:changes':
            (new Tmdb($db, $opt))->importChanges();
            break;

        case 'igdb:games':
            (new Igdb($db, $opt))->importAll();
            break;

        case 'comicvine:volumes':
            (new ComicVine($db, $opt))->importAll();
            break;

        case 'openlibrary:popularity':
            (new OpenLibrary($db, $opt))->importPopularity();
            break;
        case 'openlibrary:works':
            (new OpenLibrary($db, $opt))->importWorks();
            break;
        case 'openlibrary:cleanup':
            (new OpenLibrary($db, $opt))->cleanup();
            break;

        default:
            fwrite(STDERR, "Bilinmeyen komut: $command\n\n$help");
            exit(1);
    }

    $db->flush();
    if ($db->failed > 0) {
        Log::warn("{$db->failed} kayit yazilamadi (yukaridaki uyarilara bakin).");
    }
} catch (\Throwable $e) {
    fwrite(STDERR, 'HATA: ' . $e->getMessage() . "\n");
    if (getenv('WATCHLY_DEBUG')) {
        fwrite(STDERR, $e->getTraceAsString() . "\n");
    }
    exit(1);
}
