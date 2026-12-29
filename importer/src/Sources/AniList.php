<?php
declare(strict_types=1);

namespace Watchly\Importer\Sources;

use Watchly\Importer\Db;
use Watchly\Importer\Http;
use Watchly\Importer\Kategori;
use Watchly\Importer\Log;

/**
 * AniList: butun anime, manga, manhwa (webtoon), manhua ve light novel'ler.
 * Her kaydin MyAnimeList (MAL) kimligi de gelir; yani MAL katalogu da kapsanmis olur
 * ve sitedeki canli Jikan/MAL sonuclariyla ayni kayda baglanir (ikilenmez).
 *
 * Anahtar gerekmez. Sinir: dakikada 90 istek (yogunlukta 30). Sayfa basina 50 eser.
 *   anime ~20 bin  -> ~400 istek  (~5-15 dk)
 *   manga ~110 bin -> ~2200 istek (~30-75 dk)
 *
 * Kategori kurali:
 *   ANIME                        -> Anime
 *   MANGA + Kore/Cin/Tayvan      -> Webtoon (manhwa/manhua)
 *   MANGA + NOVEL (light novel)  -> Kitap
 *   MANGA (diger)                -> Manga
 */
final class AniList
{
    private const API = 'https://graphql.anilist.co';

    private const QUERY = <<<'GQL'
query ($page: Int, $type: MediaType, $sort: [MediaSort], $ids: [Int]) {
  Page(page: $page, perPage: 50) {
    pageInfo { hasNextPage currentPage }
    media(type: $type, sort: $sort, id_in: $ids) {
      id idMal type format countryOfOrigin isAdult
      title { romaji english native }
      synonyms
      startDate { year month day }
      coverImage { extraLarge large }
      bannerImage
      genres
      description(asHtml: false)
      averageScore meanScore popularity trending favourites
      studios(isMain: true) { nodes { name } }
      staff(perPage: 3, sort: [RELEVANCE]) { nodes { name { full } } }
      trailer { id site }
    }
  }
}
GQL;

    private Http $http;

    public function __construct(private Db $db, private array $opt)
    {
        // 90/dk = 1.5/sn; guvenli taraf: 1.2/sn
        $this->http = new Http((float)($opt['rps'] ?? 1.2));
    }

    /** anilist:anime / anilist:manga */
    public function importAll(string $type): void
    {
        $type = strtoupper($type) === 'MANGA' ? 'MANGA' : 'ANIME';
        $job = 'anilist:' . strtolower($type);
        if (!empty($this->opt['reset'])) {
            $this->db->resetState($job);
        }

        // AniList API'si sayfa sayfa en fazla 5000 kayda izin veriyor ("Page depth exceeds maximum")
        // ve "id'den buyuk" filtresi yok. Bu yuzden kimlikler 50'lik araliklarla taranir
        // (id_in: [1..50], [51..100], ...). Boylece sinir yok ve tarihsiz eserler de kacmaz.
        // Kaldigi yer: taranan son kimlik.
        $stateJob = $job . ':id';
        if (!empty($this->opt['reset'])) {
            $this->db->resetState($stateJob);
        }
        $lastId = max(0, (int)($this->db->getState($stateJob) ?? 0));
        $maxPages = (int)($this->opt['pages'] ?? 0);
        // Yetiskin (+18) eserler de alinir; is_adult ile isaretlenir (anasayfada gosterilmez, aramada cikar).
        $includeAdult = empty($this->opt['no-adult']);
        $saved = 0;
        $pagesDone = 0;

        // En buyuk kimlik (bu turdeki en yeni eser)
        $top = $this->query(['page' => 1, 'type' => $type, 'sort' => ['ID_DESC']]);
        $maxId = (int)($top['data']['Page']['media'][0]['id'] ?? 0);
        if ($maxId <= 0) {
            Log::warn("AniList: en buyuk kimlik alinamadi");
            return;
        }
        Log::info("$job: kimlik $lastId -> $maxId taraniyor");

        while ($lastId < $maxId) {
            $ids = range($lastId + 1, min($lastId + 50, $maxId));
            $json = $this->query(['page' => 1, 'type' => $type, 'sort' => ['ID'], 'ids' => $ids]);
            $media = $json['data']['Page']['media'] ?? null;
            if (!is_array($media)) {
                Log::warn("AniList bos cevap (kimlik {$ids[0]}-" . end($ids) . ")");
                break;
            }

            foreach ($media as $m) {
                if (!$includeAdult && !empty($m['isAdult'])) {
                    continue;
                }
                $item = $this->map($m);
                if ($item !== null && $this->db->upsert($item) !== null) {
                    $saved++;
                }
            }

            $lastId = end($ids);
            $this->db->setState($stateJob, (string)$lastId, ['saved' => $saved, 'max' => $maxId]);
            $pagesDone++;
            if ($pagesDone % 50 === 0) {
                Log::info(sprintf('%s: kimlik %d/%d (%%%d), bu calismada %d eser', $job, $lastId, $maxId, (int)(100 * $lastId / $maxId), $saved));
            }

            if ($maxPages > 0 && $pagesDone >= $maxPages) {
                break;
            }
        }

        $this->db->analyze();
        Log::info("$job bitti: $saved eser.");
    }

    /** anilist:trending -> anasayfa icin haftanin populerleri (anime + manga + webtoon) */
    public function importTrending(): void
    {
        $this->db->resetTrending('anilist', [Kategori::ANIME, Kategori::MANGA, Kategori::WEBTOON, Kategori::KITAP]);
        foreach (['ANIME', 'MANGA'] as $type) {
            $rank = 0;
            for ($page = 1; $page <= 3; $page++) {
                $json = $this->query(['page' => $page, 'type' => $type, 'sort' => ['TRENDING_DESC']]);
                foreach ($json['data']['Page']['media'] ?? [] as $m) {
                    if (!empty($m['isAdult'])) {
                        continue;
                    }
                    $rank++;
                    $item = $this->map($m);
                    if ($item !== null) {
                        $item['trending'] = 1000 - $rank;
                        $this->db->upsert($item);
                    }
                }
            }
            Log::info("AniList trending $type: $rank eser");
        }
        $this->db->flush();
    }

    private function query(array $variables): ?array
    {
        $body = json_encode(['query' => self::QUERY, 'variables' => $variables]);
        return $this->http->postJson(self::API, $body, ['Content-Type: application/json']);
    }

    public function map(array $m): ?array
    {
        $t = $m['title'] ?? [];
        $title = $t['english'] ?? null ?: ($t['romaji'] ?? null) ?: ($t['native'] ?? null);
        if (!$title || empty($m['id'])) {
            return null;
        }

        $isAnime = ($m['type'] ?? '') === 'ANIME';
        $country = $m['countryOfOrigin'] ?? 'JP';
        $format = $m['format'] ?? '';
        if ($isAnime) {
            $kategori = Kategori::ANIME;
        } elseif ($format === 'NOVEL') {
            $kategori = Kategori::KITAP;
        } elseif (in_array($country, ['KR', 'CN', 'TW'], true)) {
            $kategori = Kategori::WEBTOON;
        } else {
            $kategori = Kategori::MANGA;
        }

        $alt = [];
        foreach (['romaji', 'native', 'english'] as $k) {
            if (!empty($t[$k]) && $t[$k] !== $title) {
                $alt[] = ['title' => $t[$k], 'lang' => $k];
            }
        }
        foreach ($m['synonyms'] ?? [] as $s) {
            $alt[] = ['title' => $s, 'lang' => 'syn'];
        }

        $sd = $m['startDate'] ?? [];
        $release = (!empty($sd['year']) && !empty($sd['month']) && !empty($sd['day']))
            ? sprintf('%04d-%02d-%02d', $sd['year'], $sd['month'], $sd['day'])
            : null;
        $score = $m['averageScore'] ?? $m['meanScore'] ?? null;

        $creators = $isAnime
            ? array_map(fn($n) => $n['name'], $m['studios']['nodes'] ?? [])
            : array_map(fn($n) => $n['name']['full'] ?? '', $m['staff']['nodes'] ?? []);

        $trailer = null;
        if (!empty($m['trailer']['id'])) {
            $trailer = ($m['trailer']['site'] ?? '') === 'dailymotion'
                ? 'https://www.dailymotion.com/video/' . $m['trailer']['id']
                : 'https://www.youtube.com/watch?v=' . $m['trailer']['id'];
        }

        $malKey = $isAnime ? 'mal_anime' : 'mal_manga';

        return [
            'kategori' => $kategori,
            'source' => 'anilist',
            'source_id' => (string)$m['id'],
            'title' => $title,
            'original_title' => $t['native'] ?? null,
            'year' => $sd['year'] ?? null,
            'release_date' => $release,
            'poster_url' => $m['coverImage']['large'] ?? ($m['coverImage']['extraLarge'] ?? null),
            'backdrop_url' => $m['bannerImage'] ?? null,
            'genres' => implode(', ', array_slice($m['genres'] ?? [], 0, 4)),
            'overview' => isset($m['description']) ? preg_replace('/<br\s*\/?>/i', ' ', (string)$m['description']) : null,
            'score' => $score !== null ? round($score / 10, 1) : null,
            'popularity' => (float)($m['popularity'] ?? 0),
            'creators' => implode(', ', array_filter(array_slice($creators, 0, 3))),
            'trailer_url' => $trailer,
            'is_adult' => !empty($m['isAdult']),
            'external_ids' => array_filter([
                $malKey => !empty($m['idMal']) ? (string)$m['idMal'] : null,
            ]),
            'alt_titles' => array_slice($alt, 0, 25),
        ];
    }
}
