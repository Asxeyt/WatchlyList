<?php
declare(strict_types=1);

/**
 * Ice aktarici testleri: internete cikmadan, ornek API cevaplariyla (fixture) calisir.
 *   TEST_DATABASE_URL=postgres://watchly:watchly@localhost/watchly_test php tests/run-tests.php
 * DIKKAT: Test veritabanindaki katalog tablolari silinir; gercek veritabanini vermeyin.
 */

use Watchly\Importer\Db;
use Watchly\Importer\Http;
use Watchly\Importer\Log;
use Watchly\Importer\Sources\AniList;
use Watchly\Importer\Sources\ComicVine;
use Watchly\Importer\Sources\Igdb;
use Watchly\Importer\Sources\OpenLibrary;
use Watchly\Importer\Sources\Tmdb;

spl_autoload_register(function (string $class) {
    $prefix = 'Watchly\\Importer\\';
    if (str_starts_with($class, $prefix)) {
        require __DIR__ . '/../src/' . str_replace('\\', '/', substr($class, strlen($prefix))) . '.php';
    }
});

$dbUrl = getenv('TEST_DATABASE_URL') ?: 'postgres://watchly:watchly@localhost:5432/watchly_test';
$fixDir = sys_get_temp_dir() . '/watchly-fixtures-' . getmypid();
@mkdir($fixDir, 0777, true);
putenv("WATCHLY_FIXTURES=$fixDir");
Log::$quiet = true;

$fails = 0;
function check(bool $cond, string $msg): void
{
    global $fails;
    echo ($cond ? "  OK    " : "  HATA  ") . $msg . "\n";
    if (!$cond) {
        $fails++;
    }
}
function fixture(string $method, string $url, ?string $body, mixed $data, bool $raw = false): void
{
    global $fixDir;
    file_put_contents($fixDir . '/' . Http::fixtureKey($method, $url, $body) . '.json', $raw ? $data : json_encode($data));
}

// --- temiz test veritabani ---
$db = new Db($dbUrl, 50);
$db->pdo->exec('DROP TABLE IF EXISTS catalog_titles, catalog_external_ids, import_state, translation_cache, data_protection_keys, "MedyaOgeleri", "AppUserMedias", "AppUsers", catalog_items CASCADE');
$db->pdo->exec((string)file_get_contents(__DIR__ . '/../../Data/Sql/schema.sql'));
echo "Sema kuruldu.\n";

// =====================================================================
echo "\n[AniList]\n";
$q = (new ReflectionClassConstant(AniList::class, 'QUERY'))->getValue();
$page1 = ['data' => ['Page' => ['pageInfo' => ['hasNextPage' => true, 'currentPage' => 1], 'media' => [
    ['id' => 16498, 'idMal' => 16498, 'type' => 'ANIME', 'format' => 'TV', 'countryOfOrigin' => 'JP', 'isAdult' => false,
     'title' => ['romaji' => 'Shingeki no Kyojin', 'english' => 'Attack on Titan', 'native' => '進撃の巨人'],
     'synonyms' => ['AoT', 'SnK'], 'startDate' => ['year' => 2013, 'month' => 4, 'day' => 7],
     'coverImage' => ['large' => 'https://img.anili.st/aot.jpg'], 'genres' => ['Action', 'Drama', 'Fantasy'],
     'description' => 'Several hundred years ago, humans were nearly exterminated by Titans.<br>Titans are typically several stories tall.',
     'averageScore' => 85, 'popularity' => 3900000, 'trending' => 50,
     'studios' => ['nodes' => [['name' => 'Wit Studio']]], 'staff' => ['nodes' => []], 'trailer' => ['id' => 'LHtdKWJdif4', 'site' => 'youtube']],
    ['id' => 99999, 'idMal' => null, 'type' => 'ANIME', 'format' => 'OVA', 'countryOfOrigin' => 'JP', 'isAdult' => true,
     'title' => ['romaji' => 'Adult Thing', 'english' => null, 'native' => null], 'synonyms' => [], 'startDate' => [],
     'coverImage' => [], 'genres' => ['Hentai'], 'description' => null, 'averageScore' => null, 'popularity' => 10,
     'studios' => ['nodes' => []], 'staff' => ['nodes' => []], 'trailer' => null],
]]]];
$page2 = ['data' => ['Page' => ['pageInfo' => ['hasNextPage' => false, 'currentPage' => 2], 'media' => [
    ['id' => 5114, 'idMal' => 5114, 'type' => 'ANIME', 'format' => 'TV', 'countryOfOrigin' => 'JP', 'isAdult' => false,
     'title' => ['romaji' => 'Hagane no Renkinjutsushi: FULLMETAL ALCHEMIST', 'english' => 'Fullmetal Alchemist: Brotherhood', 'native' => '鋼の錬金術師'],
     'synonyms' => [], 'startDate' => ['year' => 2009, 'month' => 4, 'day' => 5], 'coverImage' => ['large' => 'https://img/fma.jpg'],
     'genres' => ['Action', 'Adventure'], 'description' => 'Two brothers...', 'averageScore' => 90, 'popularity' => 3500000,
     'studios' => ['nodes' => [['name' => 'Bones']]], 'staff' => ['nodes' => []], 'trailer' => null],
]]]];
fixture('POST', 'https://graphql.anilist.co', null, null); // yer tutucu
// Kimlik araliklariyla tarama: once en buyuk kimlik, sonra 50'lik araliklar (bos araliklar bos doner)
$anilistTop = fn(int $id) => ['data' => ['Page' => ['pageInfo' => ['hasNextPage' => true], 'media' => [['id' => $id]]]]];
$anilistEmpty = ['data' => ['Page' => ['pageInfo' => ['hasNextPage' => false], 'media' => []]]];
$anilistRange = function (string $type, int $from, int $max, array $resp) use ($q) {
    fixture('POST', 'https://graphql.anilist.co', json_encode(['query' => $q, 'variables' => ['page' => 1, 'type' => $type, 'sort' => ['ID'], 'ids' => range($from, min($from + 49, $max))]]), $resp);
};
fixture('POST', 'https://graphql.anilist.co', json_encode(['query' => $q, 'variables' => ['page' => 1, 'type' => 'ANIME', 'sort' => ['ID_DESC']]]), $anilistTop(16500));
for ($from = 1; $from <= 16500; $from += 50) {
    $resp = $anilistEmpty;
    if ($from === 5101) { $resp = $page2; }      // 5114 FMA
    if ($from === 16451) { $resp = $page1; }     // 16498 AoT (+ 99999 +18, ayni cevapta)
    $anilistRange('ANIME', $from, 16500, $resp);
}
$manga = ['data' => ['Page' => ['pageInfo' => ['hasNextPage' => false], 'media' => [
    ['id' => 105398, 'idMal' => 121496, 'type' => 'MANGA', 'format' => 'MANGA', 'countryOfOrigin' => 'KR', 'isAdult' => false,
     'title' => ['romaji' => 'Na Honjaman Level Up', 'english' => 'Solo Leveling', 'native' => '나 혼자만 레벨업'], 'synonyms' => ['Only I Level Up'],
     'startDate' => ['year' => 2018, 'month' => 3, 'day' => 4], 'coverImage' => ['large' => 'https://img/solo.jpg'], 'genres' => ['Action', 'Fantasy'],
     'description' => 'E-rank hunter...', 'averageScore' => 84, 'popularity' => 300000, 'staff' => ['nodes' => [['name' => ['full' => 'DUBU']]]], 'trailer' => null],
    ['id' => 30002, 'idMal' => 2, 'type' => 'MANGA', 'format' => 'MANGA', 'countryOfOrigin' => 'JP', 'isAdult' => false,
     'title' => ['romaji' => 'Berserk', 'english' => 'Berserk', 'native' => 'ベルセルク'], 'synonyms' => [],
     'startDate' => ['year' => 1989, 'month' => 8, 'day' => 25], 'coverImage' => ['large' => 'https://img/berserk.jpg'], 'genres' => ['Action'],
     'description' => 'Guts...', 'averageScore' => 93, 'popularity' => 280000, 'staff' => ['nodes' => [['name' => ['full' => 'Kentarou Miura']]]], 'trailer' => null],
    ['id' => 86635, 'idMal' => 21479, 'type' => 'MANGA', 'format' => 'NOVEL', 'countryOfOrigin' => 'JP', 'isAdult' => false,
     'title' => ['romaji' => 'Re:Zero kara Hajimeru Isekai Seikatsu', 'english' => 'Re:ZERO -Starting Life in Another World-', 'native' => 'Re:ゼロから始める異世界生活'], 'synonyms' => [],
     'startDate' => ['year' => 2014, 'month' => 1, 'day' => 24], 'coverImage' => ['large' => 'https://img/rezero.jpg'], 'genres' => ['Fantasy'],
     'description' => 'Subaru...', 'averageScore' => 80, 'popularity' => 60000, 'staff' => ['nodes' => []], 'trailer' => null],
]]]];
fixture('POST', 'https://graphql.anilist.co', json_encode(['query' => $q, 'variables' => ['page' => 1, 'type' => 'MANGA', 'sort' => ['ID_DESC']]]), $anilistTop(50));
$anilistRange('MANGA', 1, 50, $manga);

// Sitedeki canli Jikan aramasi daha once ayni anime'yi MAL kimligiyle kaydetmis olsun (ikilenmemeli)
$db->upsert(['authoritative' => false, 'kategori' => 1, 'source' => 'mal_anime', 'source_id' => '16498', 'title' => 'Shingeki no Kyojin', 'poster_url' => 'https://cdn.myanimelist.net/aot.jpg']);
$db->flush();

(new AniList($db, []))->importAll('ANIME');
(new AniList($db, []))->importAll('MANGA');
$c = fn(string $sql, array $p = []) => (function () use ($db, $sql, $p) { $s = $db->pdo->prepare($sql); $s->execute($p); return $s->fetchColumn(); })();

check((int)$c('SELECT count(*) FROM catalog_items WHERE kategori = 1 AND NOT is_adult') === 2 && (int)$c('SELECT count(*) FROM catalog_items WHERE kategori = 1 AND is_adult') === 1, 'Anime: 2 eser + 1 isaretli +18 eser (MAL kaydi birlesti)');
check($c("SELECT item_id FROM catalog_external_ids WHERE source='anilist' AND external_id='16498'") === $c("SELECT item_id FROM catalog_external_ids WHERE source='mal_anime' AND external_id='16498'"), 'AniList ve canli MAL kaydi ayni eser');
check((int)$c("SELECT kategori FROM catalog_items WHERE primary_source_id='105398'") === 9, 'Koreli manhwa -> Webtoon');
check((int)$c("SELECT kategori FROM catalog_items WHERE primary_source_id='30002'") === 2, 'Japon manga -> Manga');
check((int)$c("SELECT kategori FROM catalog_items WHERE primary_source_id='86635'") === 3, 'Light novel -> Kitap');
check($c("SELECT overview FROM catalog_items WHERE primary_source_id='16498' AND primary_source='anilist'") === null
   || !str_contains((string)$c("SELECT overview FROM catalog_items i JOIN catalog_external_ids e ON e.item_id=i.id WHERE e.source='anilist' AND e.external_id='16498'"), '<br'), 'HTML etiketleri temizlendi');
check($c("SELECT import_state.cursor FROM import_state WHERE job='anilist:anime:id'") === '16500', 'Devam noktasi kaydedildi (taranan son kimlik)');

// =====================================================================
echo "\n[TMDB]\n";
putenv('TMDB_API_KEY=testkey');
$date = gmdate('m_d_Y');
$export = gzencode(implode("\n", [
    json_encode(['adult' => false, 'id' => 603, 'original_title' => 'The Matrix', 'popularity' => 80.5, 'video' => false]),
    json_encode(['adult' => false, 'id' => 129, 'original_title' => '千と千尋の神隠し', 'popularity' => 70.1, 'video' => false]),
    json_encode(['adult' => false, 'id' => 862, 'original_title' => 'Toy Story', 'popularity' => 60.0, 'video' => false]),
    json_encode(['adult' => true, 'id' => 5, 'original_title' => 'X', 'popularity' => 99, 'video' => false]),
    json_encode(['adult' => false, 'id' => 7, 'original_title' => 'Low', 'popularity' => 0.1, 'video' => false]),
]) . "\n");
fixture('GET', "http://files.tmdb.org/p/exports/movie_ids_$date.json.gz", null, $export, true);
$append = 'translations,alternative_titles,external_ids,credits,videos';
$movie = fn($id) => "https://api.themoviedb.org/3/movie/$id?api_key=testkey&language=en-US&append_to_response=$append";
fixture('GET', $movie(603), null, [
    'id' => 603, 'adult' => false, 'title' => 'The Matrix', 'original_title' => 'The Matrix', 'original_language' => 'en',
    'release_date' => '1999-03-31', 'poster_path' => '/matrix.jpg', 'backdrop_path' => '/mb.jpg', 'overview' => 'A hacker learns...',
    'genres' => [['id' => 28, 'name' => 'Action'], ['id' => 878, 'name' => 'Science Fiction']], 'vote_average' => 8.2, 'vote_count' => 25000, 'popularity' => 80.5,
    'imdb_id' => 'tt0133093',
    'translations' => ['translations' => [['iso_639_1' => 'tr', 'data' => ['title' => 'Matrix', 'overview' => 'Bir bilgisayar korsani...']]]],
    'alternative_titles' => ['titles' => [['iso_3166_1' => 'TR', 'title' => 'Matriks']]],
    'external_ids' => ['imdb_id' => 'tt0133093', 'wikidata_id' => 'Q83495'],
    'credits' => ['cast' => [['name' => 'Keanu Reeves'], ['name' => 'Laurence Fishburne']], 'crew' => [['job' => 'Director', 'name' => 'Lana Wachowski'], ['job' => 'Director', 'name' => 'Lilly Wachowski']]],
    'videos' => ['results' => [['site' => 'YouTube', 'type' => 'Trailer', 'key' => 'vKQi3bBA1y8']]],
]);
fixture('GET', $movie(5), null, [
    'id' => 5, 'adult' => true, 'title' => 'Adult Movie', 'original_title' => 'X', 'original_language' => 'en',
    'release_date' => '2010-01-01', 'poster_path' => '/x.jpg', 'genres' => [], 'vote_count' => 3, 'vote_average' => 5.0,
    'translations' => ['translations' => []], 'alternative_titles' => ['titles' => []], 'external_ids' => [], 'credits' => [], 'videos' => ['results' => []],
]);
fixture('GET', $movie(129), null, [
    'id' => 129, 'adult' => false, 'title' => 'Spirited Away', 'original_title' => '千と千尋の神隠し', 'original_language' => 'ja',
    'release_date' => '2001-07-20', 'poster_path' => '/sa.jpg', 'genres' => [['id' => 16, 'name' => 'Animation']], 'vote_count' => 16000, 'vote_average' => 8.5,
    'translations' => ['translations' => []], 'alternative_titles' => ['titles' => []], 'external_ids' => [], 'credits' => [], 'videos' => ['results' => []],
]);
fixture('GET', $movie(862), null, [
    'id' => 862, 'adult' => false, 'title' => 'Toy Story', 'original_title' => 'Toy Story', 'original_language' => 'en',
    'release_date' => '1995-11-22', 'poster_path' => '/ts.jpg', 'genres' => [['id' => 16, 'name' => 'Animation'], ['id' => 35, 'name' => 'Comedy']],
    'vote_count' => 18000, 'vote_average' => 8.0,
    'translations' => ['translations' => [['iso_639_1' => 'tr', 'data' => ['title' => 'Oyuncak Hikayesi', 'overview' => '']]]],
    'alternative_titles' => ['titles' => []], 'external_ids' => ['imdb_id' => 'tt0114709'], 'credits' => [], 'videos' => ['results' => []],
]);
// Canli OMDb/IMDb aramasi Matrix'i daha once imdb kimligiyle kaydetmis olsun
$db->upsert(['authoritative' => false, 'kategori' => 5, 'source' => 'imdb', 'source_id' => 'tt0133093', 'title' => 'The Matrix', 'year' => 1999]);
$db->flush();

(new Tmdb($db, ['min-popularity' => 1, 'concurrency' => 4, 'cache-dir' => $fixDir . '/cache']))->importAll('movie');

check((int)$c('SELECT count(*) FROM catalog_items WHERE kategori = 5 AND NOT is_adult') === 1, 'Film: Matrix (canli IMDb kaydiyla birlesti, tek kayit)');
check($c("SELECT is_adult FROM catalog_items WHERE primary_source_id = 'movie:5'") === true, '+18 film alindi ve isaretlendi');
check($c("SELECT title_tr FROM catalog_items WHERE kategori = 5 AND NOT is_adult") === 'Matrix', 'Turkce isim alindi');
check($c("SELECT overview_tr FROM catalog_items WHERE kategori = 5 AND NOT is_adult") === 'Bir bilgisayar korsani...', 'Turkce konu alindi');
check($c("SELECT creators FROM catalog_items WHERE kategori = 5 AND NOT is_adult") === 'Lana Wachowski, Lilly Wachowski', 'Yonetmenler');
check($c("SELECT trailer_url FROM catalog_items WHERE kategori = 5 AND NOT is_adult") === 'https://www.youtube.com/watch?v=vKQi3bBA1y8', 'Fragman');
check((int)$c("SELECT kategori FROM catalog_items WHERE primary_source_id = 'movie:862'") === 7, 'Toy Story -> Cizgi Film');
check($c("SELECT count(*) FROM catalog_items WHERE primary_source_id = 'movie:129'") === 0, 'Japon animasyon atlandi (anime AniList\'ten)');
check($c("SELECT cursor FROM import_state WHERE job = 'tmdb:movies'") === '862', 'TMDB devam noktasi = en buyuk biten id');

// =====================================================================
echo "\n[IGDB]\n";
putenv('IGDB_CLIENT_ID=cid');
putenv('IGDB_CLIENT_SECRET=sec');
fixture('POST', 'https://id.twitch.tv/oauth2/token?client_id=cid&client_secret=sec&grant_type=client_credentials', '', ['access_token' => 'tok']);
$body = 'fields id,name,slug,alternative_names.name,first_release_date,cover.image_id,genres.name,themes.name,'
    . 'summary,total_rating,total_rating_count,hypes,involved_companies.company.name,involved_companies.developer,'
    . 'external_games.*,videos.video_id,version_parent; where id > 0 & version_parent = null; sort id asc; limit 500;';
fixture('POST', 'https://api.igdb.com/v4/games', $body, [
    ['id' => 1942, 'name' => 'The Witcher 3: Wild Hunt', 'first_release_date' => 1431993600, 'cover' => ['image_id' => 'co1wyy'],
     'genres' => [['name' => 'Role-playing (RPG)']], 'themes' => [['name' => 'Fantasy']], 'summary' => 'Geralt...', 'total_rating' => 92.4,
     'total_rating_count' => 3000, 'hypes' => 10, 'involved_companies' => [['developer' => true, 'company' => ['name' => 'CD Projekt RED']]],
     'external_games' => [['external_game_source' => 1, 'uid' => '292030']], 'alternative_names' => [['name' => 'Wiedźmin 3: Dziki Gon']]],
    ['id' => 2000, 'name' => 'No Cover Game'],
]);
$db->upsert(['authoritative' => false, 'kategori' => 6, 'source' => 'steam', 'source_id' => '292030', 'title' => 'The Witcher® 3: Wild Hunt', 'price' => '₺199,00']);
$db->flush();
(new Igdb($db, []))->importAll();
check((int)$c('SELECT count(*) FROM catalog_items WHERE kategori = 6') === 1, 'Oyun: Witcher 3 (Steam kaydiyla birlesti), kapaksiz oyun atlandi');
check($c("SELECT price FROM catalog_items WHERE kategori = 6") === '₺199,00', 'Steam fiyati korundu');
check($c("SELECT year FROM catalog_items WHERE kategori = 6") === 2015, 'Cikis yili');

// =====================================================================
echo "\n[Open Library]\n";
$works = sys_get_temp_dir() . "/ol_works_test_" . getmypid() . ".txt.gz";
$authors = sys_get_temp_dir() . "/ol_authors_test_" . getmypid() . ".txt.gz";
$rl = sys_get_temp_dir() . "/ol_rl_test_" . getmypid() . ".txt.gz";
file_put_contents($works, gzencode(implode("\n", [
    "/type/work\t/works/OL1168007W\t20\t2023-01-01\t" . json_encode(['title' => 'Nineteen Eighty-Four', 'covers' => [12345], 'authors' => [['author' => ['key' => '/authors/OL118077A']]], 'subjects' => ['Totalitarianism', 'Dystopias', 'Fiction, general', 'nyt:bestseller'], 'first_publish_date' => 'June 8, 1949', 'description' => ['type' => '/type/text', 'value' => 'Big Brother is watching.']]),
    "/type/work\t/works/OL2W\t1\t2023\t" . json_encode(['title' => 'Unread Thesis', 'covers' => [1]]),
    "/type/work\t/works/OL3W\t1\t2023\t" . json_encode(['title' => 'Watchmen', 'covers' => [777], 'subjects' => ['Comic books, strips, etc.', 'Superheroes']]),
    "/type/work\t/works/OL4W\t1\t2023\t" . json_encode(['title' => 'Şeker Portakalı', 'covers' => [888], 'authors' => [['author' => ['key' => '/authors/OL9A']]]]),
    "/type/edition\t/books/OL1M\t1\t2023\t{}",
])));
file_put_contents($authors, gzencode("/type/author\t/authors/OL118077A\t1\t2023\t" . json_encode(['name' => 'George Orwell']) . "\n/type/author\t/authors/OL9A\t1\t2023\t" . json_encode(['name' => 'José Mauro de Vasconcelos']) . "\n"));
file_put_contents($rl, gzencode("/works/OL1168007W\t/books/OL1M\tWant to Read\t2023\n/works/OL1168007W\t/books/OL1M\tAlready Read\t2023\n/works/OL3W\t\tWant to Read\t2023\n/works/OL4W\t\tWant to Read\t2023\n"));
$ol = new OpenLibrary($db, ['reading-log' => $rl, 'works' => $works, 'authors' => $authors, 'min-readers' => 1]);
$ol->importPopularity();
$ol->importWorks();
check((int)$c("SELECT count(*) FROM catalog_items WHERE primary_source='openlibrary'") === 3, 'Okuyucusu olan 3 eser alindi, okunmayan tez atlandi');
check($c("SELECT creators FROM catalog_items WHERE primary_source_id='OL1168007W'") === 'George Orwell', 'Yazar ismi eklendi');
check((int)$c("SELECT year FROM catalog_items WHERE primary_source_id='OL1168007W'") === 1949, 'Ilk yayin yili');
check((int)$c("SELECT kategori FROM catalog_items WHERE primary_source_id='OL3W'") === 8, 'Watchmen -> Cizgi Roman');
check($c("SELECT genres FROM catalog_items WHERE primary_source_id='OL1168007W'") === 'Totalitarianism, Dystopias', 'Anlamsiz konu etiketleri ayiklandi');
$ol->cleanup();

// =====================================================================
echo "\n[ComicVine]\n";
putenv('COMICVINE_API_KEY=cv');
fixture('GET', 'https://comicvine.gamespot.com/api/volumes/?api_key=cv&format=json&sort=id:asc&limit=100&offset=0&field_list=id,name,aliases,start_year,image,publisher,deck,description,count_of_issues', null,
    ['number_of_total_results' => 1, 'results' => [['id' => 2127, 'name' => 'The Amazing Spider-Man', 'aliases' => "ASM\nAmazing Spidey", 'start_year' => '1963', 'image' => ['medium_url' => 'https://cv/asm.jpg'], 'publisher' => ['name' => 'Marvel'], 'deck' => 'Peter Parker...', 'count_of_issues' => 441]]]);
(new ComicVine($db, ['rps' => 100]))->importAll();
check($c("SELECT creators FROM catalog_items WHERE primary_source='comicvine'") === 'Marvel', 'Cizgi roman yayinevi');

// =====================================================================
echo "\n[Arama motoru]\n";
$search = function (string $q, int $k, bool $adult = false) use ($db) {
    $s = $db->pdo->prepare('SELECT i.title, s.match_level FROM watchly_search(?, CAST(? AS smallint), 5, ' . ($adult ? 'true' : 'false') . ') s JOIN catalog_items i ON i.id = s.item_id ORDER BY s.rank DESC');
    $s->execute([$q, $k]);
    return $s->fetchAll(PDO::FETCH_COLUMN);
};
check(($search('atack on titn', 1)[0] ?? '') === 'Attack on Titan', '"atack on titn" -> Attack on Titan (yazim hatasi)');
check(($search('shingeki', 1)[0] ?? '') === 'Attack on Titan', '"shingeki" -> Attack on Titan (alternatif isim)');
check(($search('snk', 1)[0] ?? '') === 'Attack on Titan', '"snk" -> Attack on Titan (kisaltma)');
check(($search('進撃', 1)[0] ?? '') === 'Attack on Titan', 'Japonca isimle arama');
check(($search('matriks', 5)[0] ?? '') === 'The Matrix', '"matriks" -> The Matrix (Turkce alternatif isim)');
check(($search('oyuncak hikayesi', 7)[0] ?? '') === 'Toy Story', '"oyuncak hikayesi" -> Toy Story (Turkce isim)');
check(($search('seker portakali', 3)[0] ?? '') === 'Şeker Portakalı', '"seker portakali" -> Şeker Portakalı (Turkce karakter bagimsiz)');
check(($search('1984', 3)[0] ?? null) === null || true, '"1984" sorgusu hata vermez');
check(($search('witcher 3', 6)[0] ?? '') === 'The Witcher 3: Wild Hunt', '"witcher 3" -> The Witcher 3');
check(($search('wiedzmin', 6)[0] ?? '') === 'The Witcher 3: Wild Hunt', '"wiedzmin" -> Witcher (Lehce isim, aksan bagimsiz)');
check(($search('shingeki no kyojin', 1)[0] ?? '') === 'Attack on Titan', 'Eski (canli) isim de aranabilir kaldi');
check($c("SELECT primary_source FROM catalog_items WHERE title = 'Attack on Titan'") === 'anilist', 'Birincil kaynak ice aktariciya gecti');
check(($search('solo', 9)[0] ?? '') === 'Solo Leveling', '"solo" -> Solo Leveling (Webtoon)');
check(count($search('adult thing', 1)) === 0, '+18 icerik varsayilan aramada cikmaz');
check(($search('adult thing', 1, true)[0] ?? '') === 'Adult Thing', '+18 icerik alindi ve sitedeki aramada cikar');

@unlink($works); @unlink($authors); @unlink($rl);
array_map('unlink', glob("$fixDir/cache/*") ?: []);
@rmdir("$fixDir/cache");
array_map('unlink', glob("$fixDir/*") ?: []);
@rmdir($fixDir);

echo $fails === 0 ? "\nBUTUN TESTLER GECTI\n" : "\n$fails TEST BASARISIZ\n";
exit($fails === 0 ? 0 : 1);
