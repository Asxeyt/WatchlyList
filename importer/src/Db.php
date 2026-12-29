<?php
declare(strict_types=1);

namespace Watchly\Importer;

use PDO;

/**
 * PostgreSQL baglantisi + katalog yazma yardimcilari.
 * Butun yazma isi veritabanindaki watchly_upsert_item() fonksiyonu ile yapilir;
 * boylece web sitesi (C#) ve ice aktarici ayni kurallarla calisir.
 */
final class Db
{
    public PDO $pdo;
    private \PDOStatement $upsertStmt;
    private int $pending = 0;
    private int $batchSize;
    public int $written = 0;
    public int $failed = 0;

    public function __construct(string $databaseUrl, int $batchSize = 200)
    {
        $this->pdo = new PDO(self::toDsn($databaseUrl, $user, $pass), $user, $pass, [
            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_ASSOC,
        ]);
        $this->pdo->exec("SET application_name = 'watchly-importer'");
        $this->upsertStmt = $this->pdo->prepare('SELECT watchly_upsert_item(CAST(:p AS jsonb))');
        $this->batchSize = max(1, $batchSize);
    }

    /** postgres://user:pass@host:5432/db?sslmode=require  ->  PDO DSN */
    public static function toDsn(string $url, ?string &$user, ?string &$pass): string
    {
        if (str_starts_with($url, 'pgsql:')) {
            $user = getenv('PGUSER') ?: null;
            $pass = getenv('PGPASSWORD') ?: null;
            return $url;
        }
        $p = parse_url($url);
        if ($p === false || !isset($p['host'])) {
            throw new \InvalidArgumentException('DATABASE_URL okunamadi. Ornek: postgres://kullanici:sifre@host:5432/veritabani');
        }
        $user = isset($p['user']) ? urldecode($p['user']) : null;
        $pass = isset($p['pass']) ? urldecode($p['pass']) : null;
        $db = ltrim($p['path'] ?? '/postgres', '/');
        parse_str($p['query'] ?? '', $q);
        $ssl = $q['sslmode'] ?? (in_array($p['host'], ['localhost', '127.0.0.1', 'db', 'postgres'], true) ? 'prefer' : 'require');
        $port = $p['port'] ?? 5432;
        return "pgsql:host={$p['host']};port={$port};dbname={$db};sslmode={$ssl}";
    }

    /**
     * Tek bir eseri yazar (toplu islem icinde). Bos alanlar atlanir.
     * @param array<string, mixed> $item
     */
    public function upsert(array $item): ?int
    {
        $item = self::clean($item);
        if (empty($item['title']) || empty($item['source']) || empty($item['source_id']) || empty($item['kategori'])) {
            return null;
        }

        // Ice aktaricidan gelen veri, canli aramadan olusmus kayitlarin ismini devralabilir
        $item['authoritative'] ??= true;

        if ($this->pending === 0) {
            $this->pdo->beginTransaction();
        }

        try {
            $this->pdo->exec('SAVEPOINT item');
            $this->upsertStmt->execute([':p' => json_encode($item, JSON_UNESCAPED_UNICODE | JSON_INVALID_UTF8_SUBSTITUTE)]);
            $id = (int)$this->upsertStmt->fetchColumn();
            $this->pdo->exec('RELEASE SAVEPOINT item');
            $this->written++;
        } catch (\PDOException $e) {
            $this->pdo->exec('ROLLBACK TO SAVEPOINT item');
            $this->failed++;
            Log::warn("Yazilamadi ({$item['source']}:{$item['source_id']}): " . $e->getMessage());
            $id = null;
        }

        if (++$this->pending >= $this->batchSize) {
            $this->flush();
        }
        return $id;
    }

    public function flush(): void
    {
        if ($this->pending > 0 && $this->pdo->inTransaction()) {
            $this->pdo->commit();
        }
        $this->pending = 0;
    }

    // ---------------- ice aktarma durumu (kaldigi yerden devam) ----------------

    public function getState(string $job): ?string
    {
        $st = $this->pdo->prepare('SELECT cursor FROM import_state WHERE job = ?');
        $st->execute([$job]);
        $v = $st->fetchColumn();
        return $v === false ? null : (string)$v;
    }

    public function setState(string $job, ?string $cursor, array $info = []): void
    {
        $this->flush();
        $st = $this->pdo->prepare(
            'INSERT INTO import_state (job, cursor, info, updated_at) VALUES (?, ?, CAST(? AS jsonb), now())
             ON CONFLICT (job) DO UPDATE SET cursor = EXCLUDED.cursor, info = EXCLUDED.info, updated_at = now()'
        );
        $st->execute([$job, $cursor, json_encode($info ?: new \stdClass())]);
    }

    public function resetState(string $job): void
    {
        $this->pdo->prepare('DELETE FROM import_state WHERE job = ?')->execute([$job]);
    }

    /** Haftalik populerlik listesini sifirlar (yenisi yazilmadan once) */
    public function resetTrending(string $source, array $kategoriler): void
    {
        $this->flush();
        $in = implode(',', array_map('intval', $kategoriler));
        $st = $this->pdo->prepare("UPDATE catalog_items SET trending = 0 WHERE primary_source = ? AND kategori IN ($in) AND trending > 0");
        $st->execute([$source]);
    }

    public function analyze(): void
    {
        $this->flush();
        $this->pdo->exec('ANALYZE catalog_items');
        $this->pdo->exec('ANALYZE catalog_titles');
        $this->pdo->exec('ANALYZE catalog_external_ids');
    }

    /** @return array<int, array<string, mixed>> */
    public function stats(): array
    {
        return $this->pdo->query(
            "SELECT kategori, count(*) AS eser, count(*) FILTER (WHERE poster_url IS NOT NULL) AS posterli,
                    max(updated_at) AS son_guncelleme
               FROM catalog_items GROUP BY kategori ORDER BY kategori"
        )->fetchAll();
    }

    /** Bos string / null / bos dizi alanlarini atar, metinleri temizler */
    public static function clean(array $item): array
    {
        $out = [];
        foreach ($item as $k => $v) {
            if ($v === null || $v === '' || $v === []) {
                continue;
            }
            if (is_string($v)) {
                $v = trim(preg_replace('/\s+/u', ' ', strip_tags(html_entity_decode($v, ENT_QUOTES | ENT_HTML5, 'UTF-8'))) ?? '');
                if ($v === '') {
                    continue;
                }
            }
            $out[$k] = $v;
        }
        // Konu metninde paragraf bosluklari korunmasin diye yukarida tek bosluga indirildi.
        return $out;
    }
}
