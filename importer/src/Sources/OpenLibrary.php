<?php
declare(strict_types=1);

namespace Watchly\Importer\Sources;

use Watchly\Importer\Db;
use Watchly\Importer\Kategori;
use Watchly\Importer\Log;

/**
 * Open Library: dunyadaki kitaplar (~40 milyon eser). API ile tek tek cekmek aylar surer;
 * bu yuzden Open Library'nin herkese acik toplu dosyalari (dump) kullanilir:
 *   https://openlibrary.org/developers/dumps
 *     ol_dump_works_latest.txt.gz        (~3 GB)  - eserler
 *     ol_dump_authors_latest.txt.gz      (~0.5 GB) - yazar isimleri (istege bagli)
 *     ol_dump_reading-log_latest.txt.gz  (kucuk)  - "okumak istiyorum/okudum" kayitlari = populerlik
 *     ol_dump_ratings_latest.txt.gz      (kucuk)  - puanlar = populerlik
 *
 * 40 milyon eserin cogu kimsenin aramayacagi kayitlardir (eski baskilar, tezler...).
 * Varsayilan: en az 1 okuyucusu/puani OLAN ve kapagi olan eserler alinir (~1-2 milyon).
 * --min-readers=0 --keep-no-poster ile hepsi alinabilir (cok yer kaplar, asagidaki notlara bakin).
 *
 * Adimlar:
 *   php watchly-import.php openlibrary:popularity --reading-log=... --ratings=...
 *   php watchly-import.php openlibrary:works --works=... [--authors=...] [--min-readers=1]
 */
final class OpenLibrary
{
    public function __construct(private Db $db, private array $opt)
    {
    }

    /** Okuma listesi + puan dosyalarindan eser basina "kac kisi" sayisini cikarir */
    public function importPopularity(): void
    {
        $pdo = $this->db->pdo;
        $pdo->exec('DROP TABLE IF EXISTS ol_staging_pop_raw');
        $pdo->exec('CREATE UNLOGGED TABLE ol_staging_pop_raw (work_key text NOT NULL)');

        foreach (['reading-log', 'ratings'] as $opt) {
            $file = $this->opt[$opt] ?? null;
            if (!$file) {
                continue;
            }
            if (!is_file($file)) {
                throw new \RuntimeException("Dosya yok: $file");
            }
            Log::info("Okunuyor: $file");
            $buf = [];
            $n = 0;
            foreach (self::lines($file) as $line) {
                $first = strtok($line, "\t");
                if ($first === false) {
                    continue;
                }
                $key = self::workKey($first);
                if ($key === null) {
                    continue;
                }
                $buf[] = $key;
                if (count($buf) >= 100_000) {
                    $pdo->pgsqlCopyFromArray('ol_staging_pop_raw', $buf);
                    $n += count($buf);
                    $buf = [];
                    Log::info("  $n satir");
                }
            }
            if ($buf) {
                $pdo->pgsqlCopyFromArray('ol_staging_pop_raw', $buf);
                $n += count($buf);
            }
            Log::info("  $opt: $n satir");
        }

        $pdo->exec('DROP TABLE IF EXISTS ol_staging_pop');
        $pdo->exec('CREATE UNLOGGED TABLE ol_staging_pop AS SELECT work_key, count(*)::int AS cnt FROM ol_staging_pop_raw GROUP BY work_key');
        $pdo->exec('ALTER TABLE ol_staging_pop ADD PRIMARY KEY (work_key)');
        $pdo->exec('DROP TABLE ol_staging_pop_raw');
        $count = (int)$pdo->query('SELECT count(*) FROM ol_staging_pop')->fetchColumn();
        Log::info("Populerlik tablosu hazir: $count farkli eser");
    }

    /** Eserler dump dosyasini okuyup kataloga yazar */
    public function importWorks(): void
    {
        $file = $this->opt['works'] ?? null;
        if (!$file || !is_file($file)) {
            throw new \RuntimeException('--works=ol_dump_works_latest.txt.gz dosya yolu gerekli');
        }
        $pdo = $this->db->pdo;
        $minReaders = (int)($this->opt['min-readers'] ?? 1);
        $keepNoPoster = !empty($this->opt['keep-no-poster']);
        $includeManga = !empty($this->opt['include-manga']);
        $limit = (int)($this->opt['limit'] ?? 0);

        // Populerlik tablosunu hafizaya al (sadece esigi gecenler)
        $pop = [];
        $hasPop = (bool)$pdo->query("SELECT to_regclass('ol_staging_pop') IS NOT NULL")->fetchColumn();
        if ($hasPop) {
            $st = $pdo->prepare('SELECT work_key, cnt FROM ol_staging_pop WHERE cnt >= ?');
            $st->execute([max(1, $minReaders)]);
            while ($r = $st->fetch(\PDO::FETCH_NUM)) {
                $pop[$r[0]] = (int)$r[1];
            }
            Log::info(count($pop) . " eser populerlik esigini geciyor (>= $minReaders okuyucu)");
        } elseif ($minReaders > 0) {
            throw new \RuntimeException('Once "openlibrary:popularity" calistirin veya --min-readers=0 verin.');
        }

        $pdo->exec('DROP TABLE IF EXISTS ol_staging_work_authors');
        $pdo->exec('CREATE UNLOGGED TABLE ol_staging_work_authors (work_key text NOT NULL, author_key text NOT NULL, pos int NOT NULL)');

        $saved = 0;
        $read = 0;
        $authorBuf = [];
        foreach (self::lines($file) as $line) {
            $read++;
            if ($read % 1_000_000 === 0) {
                Log::info("openlibrary: $read satir okundu, $saved eser kaydedildi");
            }
            $parts = explode("\t", $line, 5);
            if (count($parts) < 5 || $parts[0] !== '/type/work') {
                continue;
            }
            $key = self::workKey($parts[1]);
            if ($key === null) {
                continue;
            }
            if ($minReaders > 0 && !isset($pop[$key])) {
                continue;
            }

            $w = json_decode($parts[4], true);
            if (!is_array($w)) {
                continue;
            }
            $item = $this->map($key, $w, $pop[$key] ?? 0, $keepNoPoster, $includeManga);
            if ($item === null) {
                continue;
            }
            if ($this->db->upsert($item) !== null) {
                $saved++;
                foreach (array_slice($w['authors'] ?? [], 0, 3) as $i => $a) {
                    $ak = $a['author']['key'] ?? ($a['key'] ?? null);
                    if (is_string($ak) && preg_match('~/authors/(OL\d+A)~', $ak, $m)) {
                        $authorBuf[] = "$key\t{$m[1]}\t$i";
                    }
                }
                if (count($authorBuf) >= 50_000) {
                    $pdo->pgsqlCopyFromArray('ol_staging_work_authors', $authorBuf);
                    $authorBuf = [];
                }
            }
            if ($limit > 0 && $saved >= $limit) {
                break;
            }
        }
        $this->db->flush();
        if ($authorBuf) {
            $pdo->pgsqlCopyFromArray('ol_staging_work_authors', $authorBuf);
        }
        Log::info("openlibrary: $saved eser kaydedildi");

        if (!empty($this->opt['authors'])) {
            $this->applyAuthors((string)$this->opt['authors']);
        }

        $this->db->analyze();
        Log::info('openlibrary:works bitti. Gecici tablolari silmek icin: openlibrary:cleanup');
    }

    /** Yazar isimlerini dump dosyasindan bulup eserlere "creators" olarak yazar */
    private function applyAuthors(string $file): void
    {
        if (!is_file($file)) {
            throw new \RuntimeException("Dosya yok: $file");
        }
        $pdo = $this->db->pdo;
        $needed = [];
        foreach ($pdo->query('SELECT DISTINCT author_key FROM ol_staging_work_authors') as $r) {
            $needed[$r['author_key']] = true;
        }
        Log::info(count($needed) . ' yazar ismi aranacak: ' . $file);

        $pdo->exec('DROP TABLE IF EXISTS ol_staging_authors');
        $pdo->exec('CREATE UNLOGGED TABLE ol_staging_authors (author_key text PRIMARY KEY, name text NOT NULL)');
        $buf = [];
        foreach (self::lines($file) as $line) {
            $parts = explode("\t", $line, 5);
            if (count($parts) < 5 || $parts[0] !== '/type/author') {
                continue;
            }
            if (!preg_match('~/authors/(OL\d+A)~', $parts[1], $m) || !isset($needed[$m[1]])) {
                continue;
            }
            $a = json_decode($parts[4], true);
            $name = trim((string)($a['name'] ?? ''));
            if ($name === '') {
                continue;
            }
            $buf[] = $m[1] . "\t" . str_replace(["\t", "\n", '\\'], [' ', ' ', '\\\\'], $name);
            unset($needed[$m[1]]);
            if (count($buf) >= 50_000) {
                $pdo->pgsqlCopyFromArray('ol_staging_authors', $buf);
                $buf = [];
            }
        }
        if ($buf) {
            $pdo->pgsqlCopyFromArray('ol_staging_authors', $buf);
        }

        $n = $pdo->exec(
            "UPDATE catalog_items i
                SET creators = left(x.names, 500), updated_at = now()
               FROM (SELECT wa.work_key, string_agg(a.name, ', ' ORDER BY wa.pos) AS names
                       FROM ol_staging_work_authors wa
                       JOIN ol_staging_authors a ON a.author_key = wa.author_key
                      GROUP BY wa.work_key) x
              WHERE i.primary_source = 'openlibrary' AND i.primary_source_id = x.work_key"
        );
        Log::info("Yazar ismi eklenen eser: $n");
    }

    public function cleanup(): void
    {
        foreach (['ol_staging_pop', 'ol_staging_pop_raw', 'ol_staging_work_authors', 'ol_staging_authors'] as $t) {
            $this->db->pdo->exec("DROP TABLE IF EXISTS $t");
        }
        Log::info('Gecici Open Library tablolari silindi.');
    }

    public function map(string $key, array $w, int $readers, bool $keepNoPoster, bool $includeManga): ?array
    {
        $title = trim((string)($w['title'] ?? ''));
        if ($title === '') {
            return null;
        }
        if (!empty($w['subtitle']) && mb_strlen($title) < 60) {
            $full = $title . ': ' . trim((string)$w['subtitle']);
        }

        $cover = null;
        foreach ($w['covers'] ?? [] as $c) {
            if (is_int($c) && $c > 0) {
                $cover = "https://covers.openlibrary.org/b/id/{$c}-L.jpg";
                break;
            }
        }
        if ($cover === null && !$keepNoPoster) {
            return null;
        }

        $subjects = array_values(array_filter($w['subjects'] ?? [], 'is_string'));
        $subjectText = strtolower(implode(' | ', $subjects));
        $kategori = Kategori::KITAP;
        if (preg_match('/\bmanga\b/', $subjectText)) {
            if (!$includeManga) {
                return null; // manga AniList'ten geliyor
            }
            $kategori = Kategori::MANGA;
        } elseif (preg_match('/comic books|comics \(graphic works\)|graphic novels|bandes dessin/', $subjectText)) {
            $kategori = Kategori::CIZGI_ROMAN;
        }

        $desc = $w['description'] ?? null;
        if (is_array($desc)) {
            $desc = $desc['value'] ?? null;
        }
        $year = null;
        if (!empty($w['first_publish_date']) && preg_match('/\b(1[0-9]{3}|20[0-9]{2})\b/', (string)$w['first_publish_date'], $m)) {
            $year = (int)$m[1];
        }

        // Konu basliklarindan anlamli olanlar (cok uzun / teknik olanlari alma)
        $genres = [];
        foreach ($subjects as $s) {
            $s = trim($s);
            if (mb_strlen($s) >= 3 && mb_strlen($s) <= 30 && !preg_match('/[0-9]|nyt:|accessible|protected|lending|in library|fiction, general/i', $s)) {
                $genres[] = $s;
            }
            if (count($genres) >= 4) {
                break;
            }
        }

        return [
            'kategori' => $kategori,
            'source' => 'openlibrary',
            'source_id' => $key,
            'title' => $title,
            'year' => $year,
            'poster_url' => $cover,
            'genres' => implode(', ', $genres),
            'overview' => is_string($desc) ? mb_substr($desc, 0, 4000) : null,
            'popularity' => (float)$readers,
            'alt_titles' => isset($full) ? [['title' => $full, 'lang' => 'full']] : [],
        ];
    }

    private static function workKey(string $s): ?string
    {
        return preg_match('~/works/(OL\d+W)~', $s, $m) ? $m[1] : null;
    }

    /** .gz veya duz metin dosyayi satir satir okur (bellege yuklemez) */
    private static function lines(string $file): \Generator
    {
        $gz = str_ends_with($file, '.gz');
        $h = $gz ? gzopen($file, 'rb') : fopen($file, 'rb');
        if (!$h) {
            throw new \RuntimeException("Acilamadi: $file");
        }
        try {
            while (($line = $gz ? gzgets($h, 1 << 22) : fgets($h, 1 << 22)) !== false) {
                yield rtrim($line, "\r\n");
            }
        } finally {
            $gz ? gzclose($h) : fclose($h);
        }
    }
}
