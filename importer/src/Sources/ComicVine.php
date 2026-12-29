<?php
declare(strict_types=1);

namespace Watchly\Importer\Sources;

use Watchly\Importer\Db;
use Watchly\Importer\Http;
use Watchly\Importer\Kategori;
use Watchly\Importer\Log;

/**
 * Comic Vine: cizgi romanlar (Marvel, DC, Image, Dark Horse... ~170 bin seri).
 * Ucretsiz anahtar: https://comicvine.gamespot.com/api/  -> COMICVINE_API_KEY
 * Sinir: saatte 200 istek (istek basina 100 seri) -> butun katalog ~9-10 saat.
 * Yavas oldugu icin arka planda birakin; kesilirse kaldigi yerden devam eder.
 */
final class ComicVine
{
    private const API = 'https://comicvine.gamespot.com/api';
    private Http $http;
    private string $key;

    public function __construct(private Db $db, private array $opt)
    {
        $this->key = getenv('COMICVINE_API_KEY') ?: '';
        if ($this->key === '') {
            throw new \RuntimeException('COMICVINE_API_KEY gerekli (https://comicvine.gamespot.com/api/)');
        }
        // 200 istek / saat = 1 istek / 18 sn
        $this->http = new Http((float)($opt['rps'] ?? (1 / 18)));
    }

    public function importAll(): void
    {
        $job = 'comicvine:volumes';
        if (!empty($this->opt['reset'])) {
            $this->db->resetState($job);
        }
        $offset = (int)($this->db->getState($job) ?? 0);
        $limitPages = (int)($this->opt['pages'] ?? 0);
        $pages = 0;
        $saved = 0;

        while (true) {
            $url = self::API . '/volumes/?api_key=' . rawurlencode($this->key)
                . '&format=json&sort=id:asc&limit=100&offset=' . $offset
                . '&field_list=id,name,aliases,start_year,image,publisher,deck,description,count_of_issues';
            $json = $this->http->getJson($url);
            $results = $json['results'] ?? [];
            if (!$results) {
                break;
            }
            foreach ($results as $v) {
                $item = $this->map($v);
                if ($item !== null && $this->db->upsert($item) !== null) {
                    $saved++;
                }
            }
            $offset += count($results);
            $this->db->setState($job, (string)$offset, ['saved' => $saved, 'total' => $json['number_of_total_results'] ?? null]);
            Log::info("comicvine: $offset / " . ($json['number_of_total_results'] ?? '?') . " ($saved kaydedildi)");
            $pages++;
            if (count($results) < 100 || ($limitPages > 0 && $pages >= $limitPages)) {
                break;
            }
        }
        $this->db->analyze();
    }

    public function map(array $v): ?array
    {
        if (empty($v['id']) || empty($v['name'])) {
            return null;
        }
        $img = $v['image']['medium_url'] ?? ($v['image']['small_url'] ?? null);
        if ($img !== null && str_contains($img, 'default')) {
            $img = null;
        }
        if ($img === null && empty($this->opt['keep-no-poster'])) {
            return null;
        }
        $aliases = array_filter(array_map('trim', preg_split('/\R/', (string)($v['aliases'] ?? '')) ?: []));
        $year = is_numeric($v['start_year'] ?? null) ? (int)$v['start_year'] : null;

        return [
            'kategori' => Kategori::CIZGI_ROMAN,
            'source' => 'comicvine',
            'source_id' => (string)$v['id'],
            'title' => $v['name'],
            'year' => ($year && $year > 1800 && $year < 2100) ? $year : null,
            'poster_url' => $img,
            'genres' => 'Comic',
            'overview' => $v['deck'] ?? ($v['description'] ?? null),
            'popularity' => (float)($v['count_of_issues'] ?? 0),
            'creators' => $v['publisher']['name'] ?? null,
            'alt_titles' => array_map(fn($a) => ['title' => $a, 'lang' => 'alias'], array_slice($aliases, 0, 10)),
        ];
    }
}
