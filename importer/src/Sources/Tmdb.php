<?php
declare(strict_types=1);

namespace Watchly\Importer\Sources;

use Watchly\Importer\Db;
use Watchly\Importer\Http;
use Watchly\Importer\Kategori;
use Watchly\Importer\Log;

/**
 * TMDB (The Movie Database): filmler, diziler, cizgi filmler.
 *
 * Nasil calisir:
 *  1) TMDB her gun butun film/dizi kimliklerinin listesini yayinlar (files.tmdb.org, anahtarsiz).
 *     ~1.1 milyon film, ~180 bin dizi.
 *  2) Her kimlik icin detay istenir (tek istekte: Turkce ceviri, alternatif isimler, IMDb id,
 *     oyuncular, fragman). TMDB siniri ~50 istek/sn; biz varsayilan 35/sn ve 8 paralel kullaniriz.
 *  3) Kesilirse kaldigi yerden devam eder (import_state tablosu).
 *
 * Kategori kurali:
 *  - Animasyon + Japonca  -> atlanir (anime'ler AniList'ten gelir; ikilenmesin). --include-anime ile alinir.
 *  - Animasyon (diger)    -> Cizgi Film
 *  - Diger                -> Film / Dizi
 */
final class Tmdb
{
    private const API = 'https://api.themoviedb.org/3';
    private const IMG = 'https://image.tmdb.org/t/p/';
    private const ANIMATION = 16;

    private Http $http;
    private array $authHeaders = [];
    private string $apiKeyQuery = '';

    public function __construct(private Db $db, private array $opt)
    {
        $token = getenv('TMDB_READ_TOKEN') ?: '';
        $key = getenv('TMDB_API_KEY') ?: '';
        if ($token === '' && $key === '') {
            throw new \RuntimeException('TMDB_API_KEY veya TMDB_READ_TOKEN ortam degiskeni gerekli (https://www.themoviedb.org/settings/api)');
        }
        if ($token !== '') {
            $this->authHeaders[] = 'Authorization: Bearer ' . $token;
        } else {
            $this->apiKeyQuery = 'api_key=' . rawurlencode($key) . '&';
        }
        $this->http = new Http((float)($opt['rps'] ?? 35));
    }

    /** tmdb:movies ve tmdb:tv */
    public function importAll(string $type): void
    {
        $isMovie = $type === 'movie';
        $job = $isMovie ? 'tmdb:movies' : 'tmdb:tv';
        if (!empty($this->opt['reset'])) {
            $this->db->resetState($job);
        }

        $minPop = (float)($this->opt['min-popularity'] ?? 0);
        $limit = (int)($this->opt['limit'] ?? 0);
        $concurrency = (int)($this->opt['concurrency'] ?? 8);
        $cursor = (int)($this->db->getState($job) ?? 0);

        $file = $this->downloadExport($isMovie ? 'movie_ids' : 'tv_series_ids');
        Log::info("Liste: $file  (devam noktasi id > $cursor, min populerlik $minPop)");

        // Kimlikleri sirala (devam edebilmek icin artan sirada isleriz)
        $ids = [];
        $gz = gzopen($file, 'rb');
        while (($line = gzgets($gz)) !== false) {
            $row = json_decode($line, true);
            if (!is_array($row) || !isset($row['id'])) {
                continue;
            }
            if (($row['video'] ?? false) || (!empty($row['adult']) && !empty($this->opt['no-adult']))) {
                continue;
            }
            if ((float)($row['popularity'] ?? 0) < $minPop) {
                continue;
            }
            if ((int)$row['id'] > $cursor) {
                $ids[] = (int)$row['id'];
            }
        }
        gzclose($gz);
        sort($ids);
        if ($limit > 0) {
            $ids = array_slice($ids, 0, $limit);
        }
        $total = count($ids);
        Log::info("Islenecek: $total kayit");

        $append = $isMovie
            ? 'translations,alternative_titles,external_ids,credits,videos'
            : 'translations,alternative_titles,external_ids,aggregate_credits,videos';

        $jobs = (function () use ($ids, $isMovie, $append) {
            foreach ($ids as $id) {
                yield $id => self::API . ($isMovie ? '/movie/' : '/tv/') . $id
                    . '?' . $this->apiKeyQuery . 'language=en-US&append_to_response=' . $append;
            }
        })();

        $done = 0;
        $saved = 0;
        $maxDoneId = $cursor;
        $started = microtime(true);
        // Paralel isteklerde sonuclar karisik sirada gelir; devam noktasi olarak
        // "kendisinden kucuk butun id'ler bitti" noktasini tutariz.
        $finished = [];
        $idx = array_flip($ids);
        $nextIndex = 0;

        $this->http->parallel($jobs, $concurrency, function ($id, ?array $json) use (&$done, &$saved, &$finished, &$nextIndex, &$maxDoneId, $ids, $idx, $isMovie, $job, $total, $started) {
            $done++;
            if ($json !== null) {
                $item = $isMovie ? $this->mapMovie($json) : $this->mapTv($json);
                if ($item !== null && $this->db->upsert($item) !== null) {
                    $saved++;
                }
            }

            $finished[$idx[$id]] = true;
            while (isset($finished[$nextIndex])) {
                unset($finished[$nextIndex]);
                $maxDoneId = $ids[$nextIndex];
                $nextIndex++;
            }

            if ($done % 500 === 0 || $done === $total) {
                $this->db->setState($job, (string)$maxDoneId, ['done' => $done, 'total' => $total]);
                $rate = $done / max(1, microtime(true) - $started);
                $eta = $rate > 0 ? (int)(($total - $done) / $rate) : 0;
                Log::info(sprintf('%s: %d/%d (%d kaydedildi) %.1f/sn, kalan ~%s', $job, $done, $total, $saved, $rate, gmdate('H:i:s', $eta)));
            }
        }, $this->authHeaders);

        $this->db->setState($job, (string)$maxDoneId, ['done' => $done, 'total' => $total, 'finished' => true]);
        $this->db->analyze();
        Log::info("$job bitti: $saved eser kaydedildi.");
    }

    /** tmdb:trending  -> anasayfadaki "haftanin populerleri" */
    public function importTrending(): void
    {
        $this->db->resetTrending('tmdb', [Kategori::FILM, Kategori::DIZI, Kategori::CIZGI_FILM]);
        foreach (['movie', 'tv'] as $type) {
            $rank = 0;
            for ($page = 1; $page <= 5; $page++) {
                $list = $this->http->getJson(self::API . "/trending/$type/week?" . $this->apiKeyQuery . "page=$page", $this->authHeaders);
                foreach ($list['results'] ?? [] as $row) {
                    $rank++;
                    $detail = $this->http->getJson(
                        self::API . "/$type/{$row['id']}?" . $this->apiKeyQuery . 'language=en-US&append_to_response='
                        . ($type === 'movie' ? 'translations,alternative_titles,external_ids,credits,videos' : 'translations,alternative_titles,external_ids,aggregate_credits,videos'),
                        $this->authHeaders
                    );
                    if ($detail === null) {
                        continue;
                    }
                    $item = $type === 'movie' ? $this->mapMovie($detail) : $this->mapTv($detail);
                    if ($item !== null) {
                        $item['trending'] = 1000 - $rank;
                        $this->db->upsert($item);
                    }
                }
            }
            Log::info("TMDB trending $type: $rank eser");
        }
        $this->db->flush();
    }

    /** tmdb:changes -> son N gunde degisen eserleri gunceller (gunluk cron icin) */
    public function importChanges(): void
    {
        $days = max(1, min(14, (int)($this->opt['days'] ?? 1)));
        $start = gmdate('Y-m-d', time() - $days * 86400);
        foreach (['movie', 'tv'] as $type) {
            $ids = [];
            for ($page = 1; $page <= 500; $page++) {
                $res = $this->http->getJson(self::API . "/$type/changes?" . $this->apiKeyQuery . "start_date=$start&page=$page", $this->authHeaders);
                foreach ($res['results'] ?? [] as $r) {
                    if (empty($r['adult']) || empty($this->opt['no-adult'])) {
                        $ids[] = (int)$r['id'];
                    }
                }
                if ($page >= (int)($res['total_pages'] ?? 1)) {
                    break;
                }
            }
            $ids = array_values(array_unique($ids));
            Log::info("TMDB $type: son $days gunde " . count($ids) . ' degisiklik');
            $append = $type === 'movie' ? 'translations,alternative_titles,external_ids,credits,videos' : 'translations,alternative_titles,external_ids,aggregate_credits,videos';
            $jobs = (function () use ($ids, $type, $append) {
                foreach ($ids as $id) {
                    yield $id => self::API . "/$type/$id?" . $this->apiKeyQuery . 'language=en-US&append_to_response=' . $append;
                }
            })();
            $this->http->parallel($jobs, (int)($this->opt['concurrency'] ?? 8), function ($id, ?array $json) use ($type) {
                if ($json !== null) {
                    $item = $type === 'movie' ? $this->mapMovie($json) : $this->mapTv($json);
                    if ($item !== null) {
                        $this->db->upsert($item);
                    }
                }
            }, $this->authHeaders);
        }
        $this->db->flush();
    }

    // ------------------------------------------------------------------
    // Esleme (TMDB JSON -> watchly_upsert_item JSON)
    // ------------------------------------------------------------------

    public function mapMovie(array $m): ?array
    {
        if (empty($m['title'])) {
            return null;
        }
        $kategori = $this->kategoriFor($m, Kategori::FILM);
        if ($kategori === null) {
            return null;
        }
        if (empty($this->opt['keep-no-poster']) && empty($m['poster_path'])) {
            return null;
        }

        [$titleTr, $overviewTr] = self::turkish($m['translations']['translations'] ?? [], 'title');
        $alt = [];
        foreach ($m['alternative_titles']['titles'] ?? [] as $t) {
            $alt[] = ['title' => $t['title'] ?? '', 'lang' => strtolower($t['iso_3166_1'] ?? '')];
        }

        $director = [];
        foreach ($m['credits']['crew'] ?? [] as $c) {
            if (($c['job'] ?? '') === 'Director') {
                $director[] = $c['name'];
            }
        }
        $cast = array_map(fn($c) => $c['name'], array_slice($m['credits']['cast'] ?? [], 0, 8));
        $release = self::validDate($m['release_date'] ?? null);

        return [
            'kategori' => $kategori,
            'source' => 'tmdb',
            'source_id' => 'movie:' . $m['id'],
            'is_adult' => !empty($m['adult']),
            'title' => $m['title'],
            'original_title' => $m['original_title'] ?? null,
            'title_tr' => $titleTr,
            'year' => $release ? (int)substr($release, 0, 4) : null,
            'release_date' => $release,
            'poster_url' => !empty($m['poster_path']) ? self::IMG . 'w342' . $m['poster_path'] : null,
            'backdrop_url' => !empty($m['backdrop_path']) ? self::IMG . 'w780' . $m['backdrop_path'] : null,
            'genres' => implode(', ', array_slice(array_column($m['genres'] ?? [], 'name'), 0, 4)),
            'overview' => $m['overview'] ?? null,
            'overview_tr' => $overviewTr,
            'score' => !empty($m['vote_count']) ? round((float)$m['vote_average'], 1) : null,
            'score_count' => $m['vote_count'] ?? null,
            // populerlik = oy sayisi (kaynaklar arasinda karsilastirilabilir olsun diye)
            'popularity' => max((float)($m['vote_count'] ?? 0), (float)($m['popularity'] ?? 0)),
            'creators' => implode(', ', array_slice(array_unique($director), 0, 3)),
            'cast_text' => implode(', ', $cast),
            'trailer_url' => self::trailer($m['videos']['results'] ?? []),
            'external_ids' => array_filter([
                'imdb' => $m['external_ids']['imdb_id'] ?? ($m['imdb_id'] ?? null),
                'wikidata' => $m['external_ids']['wikidata_id'] ?? null,
            ]),
            'alt_titles' => array_slice($alt, 0, 25),
        ];
    }

    public function mapTv(array $t): ?array
    {
        if (empty($t['name'])) {
            return null;
        }
        $kategori = $this->kategoriFor($t, Kategori::DIZI);
        if ($kategori === null) {
            return null;
        }
        if (empty($this->opt['keep-no-poster']) && empty($t['poster_path'])) {
            return null;
        }

        [$titleTr, $overviewTr] = self::turkish($t['translations']['translations'] ?? [], 'name');
        $alt = [];
        foreach ($t['alternative_titles']['results'] ?? [] as $a) {
            $alt[] = ['title' => $a['title'] ?? '', 'lang' => strtolower($a['iso_3166_1'] ?? '')];
        }
        $creators = array_map(fn($c) => $c['name'], $t['created_by'] ?? []);
        if (!$creators) {
            $creators = array_map(fn($n) => $n['name'], array_slice($t['networks'] ?? [], 0, 2));
        }
        $cast = array_map(fn($c) => $c['name'], array_slice($t['aggregate_credits']['cast'] ?? ($t['credits']['cast'] ?? []), 0, 8));
        $first = self::validDate($t['first_air_date'] ?? null);

        return [
            'kategori' => $kategori,
            'source' => 'tmdb',
            'source_id' => 'tv:' . $t['id'],
            'is_adult' => !empty($t['adult']),
            'title' => $t['name'],
            'original_title' => $t['original_name'] ?? null,
            'title_tr' => $titleTr,
            'year' => $first ? (int)substr($first, 0, 4) : null,
            'release_date' => $first,
            'poster_url' => !empty($t['poster_path']) ? self::IMG . 'w342' . $t['poster_path'] : null,
            'backdrop_url' => !empty($t['backdrop_path']) ? self::IMG . 'w780' . $t['backdrop_path'] : null,
            'genres' => implode(', ', array_slice(array_column($t['genres'] ?? [], 'name'), 0, 4)),
            'overview' => $t['overview'] ?? null,
            'overview_tr' => $overviewTr,
            'score' => !empty($t['vote_count']) ? round((float)$t['vote_average'], 1) : null,
            'score_count' => $t['vote_count'] ?? null,
            'popularity' => max((float)($t['vote_count'] ?? 0), (float)($t['popularity'] ?? 0)),
            'creators' => implode(', ', array_slice($creators, 0, 3)),
            'cast_text' => implode(', ', $cast),
            'trailer_url' => self::trailer($t['videos']['results'] ?? []),
            'external_ids' => array_filter([
                'imdb' => $t['external_ids']['imdb_id'] ?? null,
                'tvdb' => isset($t['external_ids']['tvdb_id']) ? (string)$t['external_ids']['tvdb_id'] : null,
                'wikidata' => $t['external_ids']['wikidata_id'] ?? null,
            ]),
            'alt_titles' => array_slice($alt, 0, 25),
        ];
    }

    private function kategoriFor(array $row, int $default): ?int
    {
        $genreIds = array_merge(array_column($row['genres'] ?? [], 'id'), $row['genre_ids'] ?? []);
        if (!in_array(self::ANIMATION, $genreIds, true)) {
            return $default;
        }
        $lang = $row['original_language'] ?? '';
        $countries = $row['origin_country'] ?? array_column($row['production_countries'] ?? [], 'iso_3166_1');
        $japanese = $lang === 'ja' || in_array('JP', (array)$countries, true);
        if ($japanese) {
            return !empty($this->opt['include-anime']) ? Kategori::ANIME : null;
        }
        return Kategori::CIZGI_FILM;
    }

    /** @return array{0: ?string, 1: ?string} [turkce isim, turkce konu] */
    private static function turkish(array $translations, string $titleKey): array
    {
        foreach ($translations as $tr) {
            if (($tr['iso_639_1'] ?? '') === 'tr') {
                $d = $tr['data'] ?? [];
                return [($d[$titleKey] ?? '') ?: null, ($d['overview'] ?? '') ?: null];
            }
        }
        return [null, null];
    }

    private static function trailer(array $videos): ?string
    {
        foreach ($videos as $v) {
            if (($v['site'] ?? '') === 'YouTube' && in_array($v['type'] ?? '', ['Trailer', 'Teaser'], true) && !empty($v['key'])) {
                return 'https://www.youtube.com/watch?v=' . $v['key'];
            }
        }
        return null;
    }

    private static function validDate(?string $d): ?string
    {
        return ($d && preg_match('/^\d{4}-\d{2}-\d{2}$/', $d)) ? $d : null;
    }

    private function downloadExport(string $name): string
    {
        $dir = $this->opt['cache-dir'] ?? (sys_get_temp_dir() . '/watchly-import');
        @mkdir($dir, 0777, true);
        // Liste her gun ~08:00 UTC'de yayinlanir; bugununki yoksa onceki gunleri dene
        for ($back = 0; $back < 4; $back++) {
            $date = gmdate('m_d_Y', time() - $back * 86400);
            $target = "$dir/{$name}_$date.json.gz";
            if (is_file($target)) {
                return $target;
            }
            $url = "http://files.tmdb.org/p/exports/{$name}_$date.json.gz";
            Log::info("Indiriliyor: $url");
            if ($this->http->download($url, $target)) {
                return $target;
            }
        }
        throw new \RuntimeException("TMDB gunluk listesi indirilemedi: $name");
    }
}
