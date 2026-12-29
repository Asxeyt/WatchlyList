<?php
declare(strict_types=1);

namespace Watchly\Importer;

/**
 * Hiz limitli, tekrar deneyen, paralel calisabilen HTTP istemcisi (curl).
 *
 *  - Her kaynak icin "saniyede en fazla N istek" siniri (API kurallarina uymak icin)
 *  - 429 / 5xx gelirse bekleyip tekrar dener (Retry-After basligina uyar)
 *  - parallel(): ayni anda birden fazla istek (TMDB detaylari gibi)
 *
 * Test icin: WATCHLY_FIXTURES=klasor ortam degiskeni verilirse internete cikmaz,
 * istek adresinin md5'i ile isimlendirilmis dosyayi okur (tests/ klasorune bakin).
 */
final class Http
{
    private float $minInterval;
    private float $lastStart = 0.0;
    private ?string $fixtures;
    /** @var array<int, float> curl handle -> Retry-After saniye */
    private array $retryAfter = [];

    public function __construct(
        private float $requestsPerSecond = 4.0,
        private int $maxRetries = 6,
        private int $timeout = 30,
        private string $userAgent = 'WatchlyImporter/3.0 (+https://github.com/Asxeyt/WatchlyList)'
    ) {
        $this->minInterval = $requestsPerSecond > 0 ? 1.0 / $requestsPerSecond : 0.0;
        $f = getenv('WATCHLY_FIXTURES');
        $this->fixtures = $f !== false && $f !== '' ? rtrim($f, '/') : null;
    }

    /** GET -> JSON dizi. 404 icin null dondurur. */
    public function getJson(string $url, array $headers = []): ?array
    {
        $res = $this->request('GET', $url, null, $headers);
        return $res === null ? null : $this->decode($res, $url);
    }

    /** POST (JSON veya duz metin govde) -> JSON dizi */
    public function postJson(string $url, string $body, array $headers = []): ?array
    {
        $res = $this->request('POST', $url, $body, $headers);
        return $res === null ? null : $this->decode($res, $url);
    }

    /** Buyuk dosyayi diske indirir (TMDB gunluk listeleri, OpenLibrary dump). */
    public function download(string $url, string $target): bool
    {
        if ($this->fixtures !== null) {
            $file = $this->fixtureFile('GET', $url, null);
            if (!is_file($file)) {
                return false;
            }
            return copy($file, $target);
        }

        $fp = fopen($target . '.part', 'wb');
        $ch = curl_init($url);
        curl_setopt_array($ch, [
            CURLOPT_FILE => $fp,
            CURLOPT_FOLLOWLOCATION => true,
            CURLOPT_USERAGENT => $this->userAgent,
            CURLOPT_CONNECTTIMEOUT => 30,
            CURLOPT_FAILONERROR => true,
        ]);
        $ok = curl_exec($ch);
        curl_close($ch);
        fclose($fp);
        if ($ok) {
            rename($target . '.part', $target);
            return true;
        }
        @unlink($target . '.part');
        return false;
    }

    /**
     * Ayni anda birden cok GET istegi.
     * @param iterable<string|int, string> $jobs  anahtar => url
     * @param callable(string|int $key, ?array $json): void $onResult
     */
    public function parallel(iterable $jobs, int $concurrency, callable $onResult, array $headers = []): void
    {
        if ($this->fixtures !== null || $concurrency <= 1) {
            foreach ($jobs as $key => $url) {
                $onResult($key, $this->getJson($url, $headers));
            }
            return;
        }

        $mh = curl_multi_init();
        $active = [];        // (int)handle => [key, url, attempt]
        $retryQueue = [];    // [readyAt, key, url, attempt]
        $iterator = (function () use ($jobs) { yield from $jobs; })();
        $exhausted = false;

        $start = function (string|int $key, string $url, int $attempt) use ($mh, &$active, $headers): void {
            $this->throttle();
            $ch = $this->makeHandle('GET', $url, null, $headers);
            curl_multi_add_handle($mh, $ch);
            $active[spl_object_id($ch)] = [$key, $url, $attempt, $ch];
        };

        while (true) {
            // Bos yer varsa yeni istek baslat (once tekrar denenecekler)
            while (count($active) < $concurrency) {
                $now = microtime(true);
                usort($retryQueue, fn($a, $b) => $a[0] <=> $b[0]);
                if ($retryQueue && $retryQueue[0][0] <= $now) {
                    [, $k, $u, $att] = array_shift($retryQueue);
                    $start($k, $u, $att);
                    continue;
                }
                if ($exhausted) {
                    break;
                }
                if (!$iterator->valid()) {
                    $exhausted = true;
                    break;
                }
                $k = $iterator->key();
                $u = $iterator->current();
                $iterator->next();
                $start($k, $u, 0);
            }

            if (!$active && !$retryQueue && $exhausted) {
                break;
            }
            if (!$active) {
                usleep(100_000);
                continue;
            }

            curl_multi_exec($mh, $running);
            curl_multi_select($mh, 0.5);

            while ($info = curl_multi_info_read($mh)) {
                $ch = $info['handle'];
                [$key, $url, $attempt] = $active[spl_object_id($ch)];
                unset($active[spl_object_id($ch)]);
                $body = curl_multi_getcontent($ch);
                $status = (int)curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
                $retryAfter = $this->retryAfterFromHandle($ch);
                curl_multi_remove_handle($mh, $ch);
                curl_close($ch);

                if ($status >= 200 && $status < 300) {
                    $onResult($key, $this->decode((string)$body, $url));
                } elseif ($status === 404) {
                    $onResult($key, null);
                } elseif (($status === 429 || $status >= 500 || $status === 0) && $attempt < $this->maxRetries) {
                    $wait = $retryAfter ?? min(60, 2 ** $attempt);
                    $retryQueue[] = [microtime(true) + $wait, $key, $url, $attempt + 1];
                } else {
                    Log::warn("HTTP $status: $url");
                    $onResult($key, null);
                }
            }
        }

        curl_multi_close($mh);
    }

    // ------------------------------------------------------------------

    private function request(string $method, string $url, ?string $body, array $headers): ?string
    {
        if ($this->fixtures !== null) {
            $file = $this->fixtureFile($method, $url, $body);
            if (!is_file($file)) {
                Log::warn("Fixture yok: $method $url -> " . basename($file));
                return null;
            }
            return (string)file_get_contents($file);
        }

        for ($attempt = 0; ; $attempt++) {
            $this->throttle();
            $ch = $this->makeHandle($method, $url, $body, $headers);
            $res = curl_exec($ch);
            $status = (int)curl_getinfo($ch, CURLINFO_RESPONSE_CODE);
            $retryAfter = $this->retryAfterFromHandle($ch);
            $err = curl_error($ch);
            curl_close($ch);

            if ($status >= 200 && $status < 300) {
                return (string)$res;
            }
            if ($status === 404) {
                return null;
            }
            if (($status === 429 || $status >= 500 || $status === 0) && $attempt < $this->maxRetries) {
                $wait = $retryAfter ?? min(60, 2 ** $attempt);
                Log::info("HTTP $status ($err), {$wait}s bekleniyor: $url");
                sleep((int)ceil($wait));
                continue;
            }
            throw new \RuntimeException("HTTP $status $method $url: " . substr((string)$res, 0, 300));
        }
    }

    /** @return \CurlHandle */
    private function makeHandle(string $method, string $url, ?string $body, array $headers)
    {
        $ch = curl_init($url);
        $h = array_merge(['Accept: application/json', 'Accept-Encoding: gzip'], $headers);
        curl_setopt_array($ch, [
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_FOLLOWLOCATION => true,
            CURLOPT_TIMEOUT => $this->timeout,
            CURLOPT_CONNECTTIMEOUT => 15,
            CURLOPT_USERAGENT => $this->userAgent,
            CURLOPT_ENCODING => '',
            CURLOPT_HTTPHEADER => $h,
            CURLOPT_HEADERFUNCTION => function ($handle, $line) {
                if (stripos($line, 'Retry-After:') === 0) {
                    $v = trim(substr($line, 12));
                    if (is_numeric($v)) {
                        $this->retryAfter[spl_object_id($handle)] = max(1.0, (float)$v);
                    }
                }
                return strlen($line);
            },
        ]);
        if ($method === 'POST') {
            curl_setopt($ch, CURLOPT_POST, true);
            curl_setopt($ch, CURLOPT_POSTFIELDS, $body ?? '');
        }
        return $ch;
    }

    private function retryAfterFromHandle($ch): ?float
    {
        $id = spl_object_id($ch);
        $v = $this->retryAfter[$id] ?? null;
        unset($this->retryAfter[$id]);
        return $v;
    }

    private function throttle(): void
    {
        if ($this->minInterval <= 0) {
            return;
        }
        $now = microtime(true);
        $wait = $this->lastStart + $this->minInterval - $now;
        if ($wait > 0) {
            usleep((int)($wait * 1_000_000));
        }
        $this->lastStart = microtime(true);
    }

    private function decode(string $body, string $url): ?array
    {
        if ($body === '') {
            return null;
        }
        $json = json_decode($body, true);
        if (!is_array($json)) {
            Log::warn("JSON okunamadi: $url");
            return null;
        }
        return $json;
    }

    public static function fixtureKey(string $method, string $url, ?string $body): string
    {
        return md5($method . ' ' . $url . ($body !== null ? "\n" . $body : ''));
    }

    private function fixtureFile(string $method, string $url, ?string $body): string
    {
        return $this->fixtures . '/' . self::fixtureKey($method, $url, $body) . '.json';
    }
}
