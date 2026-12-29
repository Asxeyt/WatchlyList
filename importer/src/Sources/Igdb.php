<?php
declare(strict_types=1);

namespace Watchly\Importer\Sources;

use Watchly\Importer\Db;
use Watchly\Importer\Http;
use Watchly\Importer\Kategori;
use Watchly\Importer\Log;

/**
 * IGDB (Twitch): dunyadaki oyunlarin en buyuk veritabani (~300 bin+ oyun).
 * Ucretsiz; Twitch gelistirici hesabi ile IGDB_CLIENT_ID ve IGDB_CLIENT_SECRET alinir:
 *   https://api-docs.igdb.com/#account-creation
 * Sinir: saniyede 4 istek, istek basina 500 oyun -> butun katalog ~10-20 dakika.
 * Steam kimligi de kaydedilir; sitedeki canli Steam sonuclariyla ayni kayda baglanir.
 */
final class Igdb
{
    private const API = 'https://api.igdb.com/v4';
    private const IMG = 'https://images.igdb.com/igdb/image/upload/';
    private const STEAM_SOURCE = 1;

    private Http $http;
    private array $headers;

    public function __construct(private Db $db, private array $opt)
    {
        $clientId = getenv('IGDB_CLIENT_ID') ?: '';
        $secret = getenv('IGDB_CLIENT_SECRET') ?: '';
        if ($clientId === '' || $secret === '') {
            throw new \RuntimeException('IGDB_CLIENT_ID ve IGDB_CLIENT_SECRET gerekli (https://dev.twitch.tv/console/apps)');
        }
        $this->http = new Http((float)($opt['rps'] ?? 3.5));
        $token = $this->http->postJson(
            'https://id.twitch.tv/oauth2/token?client_id=' . rawurlencode($clientId)
            . '&client_secret=' . rawurlencode($secret) . '&grant_type=client_credentials',
            ''
        );
        if (empty($token['access_token'])) {
            throw new \RuntimeException('IGDB/Twitch token alinamadi. Client ID/Secret dogru mu?');
        }
        $this->headers = [
            'Client-ID: ' . $clientId,
            'Authorization: Bearer ' . $token['access_token'],
            'Content-Type: text/plain',
        ];
    }

    /** igdb:games */
    public function importAll(): void
    {
        $job = 'igdb:games';
        if (!empty($this->opt['reset'])) {
            $this->db->resetState($job);
        }
        $cursor = (int)($this->db->getState($job) ?? 0);
        $limit = (int)($this->opt['limit'] ?? 0);
        $saved = 0;
        $seen = 0;

        while (true) {
            $body = 'fields id,name,slug,alternative_names.name,first_release_date,cover.image_id,genres.name,themes.name,'
                . 'summary,total_rating,total_rating_count,hypes,'
                . 'involved_companies.company.name,involved_companies.developer,'
                . 'external_games.*,videos.video_id,version_parent; '
                . "where id > $cursor & version_parent = null; sort id asc; limit 500;";
            $rows = $this->http->postJson(self::API . '/games', $body, $this->headers);
            if (!$rows) {
                break;
            }

            foreach ($rows as $g) {
                $seen++;
                $cursor = max($cursor, (int)$g['id']);
                $item = $this->map($g);
                if ($item !== null && $this->db->upsert($item) !== null) {
                    $saved++;
                }
            }
            $this->db->setState($job, (string)$cursor, ['saved' => $saved]);
            Log::info("igdb: id $cursor'a kadar, $saved oyun kaydedildi");

            if (count($rows) < 500 || ($limit > 0 && $seen >= $limit)) {
                break;
            }
        }

        $this->db->analyze();
        Log::info("igdb:games bitti: $saved oyun.");
    }

    public function map(array $g): ?array
    {
        if (empty($g['name']) || empty($g['id'])) {
            return null;
        }
        if (empty($this->opt['keep-no-poster']) && empty($g['cover']['image_id'])) {
            return null;
        }

        $release = !empty($g['first_release_date']) ? gmdate('Y-m-d', (int)$g['first_release_date']) : null;
        $genres = array_merge(array_column($g['genres'] ?? [], 'name'), array_column($g['themes'] ?? [], 'name'));

        $devs = [];
        foreach ($g['involved_companies'] ?? [] as $ic) {
            if (!empty($ic['developer']) && !empty($ic['company']['name'])) {
                $devs[] = $ic['company']['name'];
            }
        }

        $external = [];
        foreach ($g['external_games'] ?? [] as $e) {
            // IGDB 2025'te "category" alanini "external_game_source" olarak degistirdi; ikisine de bak
            $src = (int)($e['external_game_source'] ?? $e['category'] ?? 0);
            if ($src === self::STEAM_SOURCE && !empty($e['uid'])) {
                $external['steam'] = (string)$e['uid'];
            }
        }

        $alt = array_map(fn($a) => ['title' => $a['name'] ?? '', 'lang' => 'alt'], $g['alternative_names'] ?? []);
        $video = $g['videos'][0]['video_id'] ?? null;

        return [
            'kategori' => Kategori::OYUN,
            'source' => 'igdb',
            'source_id' => (string)$g['id'],
            'title' => $g['name'],
            'year' => $release ? (int)substr($release, 0, 4) : null,
            'release_date' => $release,
            'poster_url' => !empty($g['cover']['image_id']) ? self::IMG . 't_cover_big/' . $g['cover']['image_id'] . '.jpg' : null,
            'genres' => implode(', ', array_slice(array_unique($genres), 0, 4)),
            'overview' => $g['summary'] ?? null,
            'score' => isset($g['total_rating']) ? round($g['total_rating'] / 10, 1) : null,
            'score_count' => $g['total_rating_count'] ?? null,
            'popularity' => (float)(($g['total_rating_count'] ?? 0) + ($g['hypes'] ?? 0)),
            'creators' => implode(', ', array_slice(array_unique($devs), 0, 3)),
            'trailer_url' => $video ? 'https://www.youtube.com/watch?v=' . $video : null,
            'external_ids' => $external,
            'alt_titles' => array_slice($alt, 0, 20),
        ];
    }
}
