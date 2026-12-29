# Watchly'yi VPS'e taşıma

Sonuç: Site kendi sunucunda çalışır. Alan adın otomatik HTTPS ile açılır, site hiç uyumaz,
bütün katalog sığar. Her gece yedek alınır ve katalog kendiliğinden güncellenir.

Komutların hepsi **Mac'teki Terminal'de**, proje klasöründe çalıştırılır:

```bash
cd ~/Desktop/WatchlyWEB-2.0
```

---

## 1. SSH anahtarı oluştur (bir kere)

Sunucuya şifresiz ve güvenli bağlanmak için:

```bash
ssh-keygen -t ed25519 -C watchly
```

Sorulan her şeye Enter'a basabilirsin. Sonra açık anahtarı kopyala (2. adımda yapıştıracaksın):

```bash
pbcopy < ~/.ssh/id_ed25519.pub
```

## 2. VPS kirala

Önerim: **Hetzner Cloud** (https://www.hetzner.com/cloud). Başka bir sağlayıcı da olur, şartlar aynı.

| Seçenek | Ne seçmeli |
|---|---|
| İşletim sistemi | **Ubuntu 24.04** |
| Boyut | En az **2 vCPU, 4 GB RAM, 40 GB disk** (Hetzner'de CX22 / CPX21 civarı) |
| Konum | Türkiye'ye yakın olan: Almanya (Nürnberg/Falkenstein) veya Finlandiya (Helsinki) |
| SSH Key | 1. adımda kopyaladığın anahtarı yapıştır |
| IPv4 | Açık olsun |

Sunucu açılınca bir **IP adresi** verilir (örnek: `65.21.10.20`). Aşağıda `SUNUCU_IP` yazan yerlere bunu yaz.

> Kitaplar (Open Library) da eklenecekse 80 GB disk seç.

## 3. Alan adını sunucuya yönlendir

Alan adını aldığın yerin (GoDaddy, Natro, İsimTescil, Cloudflare...) **DNS ayarlarında**:

| Tür | Ad | Değer |
|---|---|---|
| A | `@` | `SUNUCU_IP` |
| A | `www` | `SUNUCU_IP` |

Render için eklediğin eski `CNAME` / `A` kayıtlarını sil. Değişikliğin yayılması birkaç dakika ile birkaç saat sürebilir.
Kontrol etmek için:

```bash
dig +short alanadin.com
```

Bu komut `SUNUCU_IP` adresini gösteriyorsa yönlendirme tamamdır.

> Cloudflare kullanıyorsan ilk kurulumda bulutu **gri** (DNS only) yap. Sertifika alındıktan sonra turuncuya çevirebilirsin (SSL modu: Full).

## 4. İlk kurulum (tek komut)

```bash
bash deploy/yukle.sh root@SUNUCU_IP --ilk alanadin.com
```

Bu komut şunları yapar:
- Kodu sunucuya kopyalar (`/opt/watchly`).
- Docker'ı, güvenlik duvarını (sadece 22/80/443 açık) ve otomatik güvenlik güncellemelerini kurar.
- Uzun, rastgele bir veritabanı şifresi üretir.
- Her gece yedek almayı ve katalog güncellemelerini zamanlar.
- Siteyi başlatır.

Bitince `https://alanadin.com` açılır. İlk sefer 3–5 dakika sürer.

## 5. Kataloğu bilgisayardan sunucuya kopyala

Bilgisayardaki Docker'da AniList'ten çekilen eserler var. Sunucuda saatlerce baştan indirmek yerine kopyala:

```bash
bash deploy/katalog-aktar.sh root@SUNUCU_IP
```

> Bu sadece eserleri kopyalar; kullanıcılar, listeler ve mesajlar kopyalanmaz.
> Sunucudaki katalog boş değilse komut kendini durdurur, hiçbir şeyin üstüne yazmaz.

Bilgisayardaki içe aktarma bitmeden de kopyalayabilirsin. Kalan kısmını sunucu her hafta kendisi tamamlar.

## 6. API anahtarlarını ekle (TMDB, IGDB, Comic Vine)

```bash
ssh root@SUNUCU_IP
nano /opt/watchly/deploy/.env
```

İlgili satırları doldur. Kaydetmek için `Ctrl+O`, Enter, çıkmak için `Ctrl+X`. Sonra sunucudayken büyük içe aktarmaları başlat:

```bash
cd /opt/watchly
nohup bash -c 'deploy/ice-aktar.sh tmdb:movies --reset; deploy/ice-aktar.sh tmdb:tv --reset; deploy/ice-aktar.sh igdb:games; deploy/ice-aktar.sh comicvine:volumes; deploy/ice-aktar.sh tmdb:trending' >/dev/null 2>&1 &
```

Terminali kapatsan da devam eder. İlerlemeyi görmek için:

```bash
tail -f /opt/watchly/logs/ice-aktar.log
```

Durum özeti:

```bash
/opt/watchly/deploy/ice-aktar.sh stats
```

## 7. Render'ı kapat

Yeni site birkaç gün sorunsuz çalıştıktan sonra Render'daki servisi silebilirsin. Neon'daki eski veritabanını da silebilirsin.

---

## Günlük kullanım

**Kodu değiştirdin, siteyi güncelle** (veritabanı ve kullanıcılar korunur):
```bash
bash deploy/yukle.sh root@SUNUCU_IP
```

**Site çalışıyor mu, loglar:**
```bash
ssh root@SUNUCU_IP 'cd /opt/watchly && docker compose -f docker-compose.prod.yml --env-file deploy/.env ps'
```
```bash
ssh root@SUNUCU_IP 'cd /opt/watchly && docker compose -f docker-compose.prod.yml --env-file deploy/.env logs --tail 100 web'
```

**Yedekler:** her gece 03:00'te `/opt/watchly/backups/` klasörüne alınır, son 14 gün saklanır.
Bir yedeği bilgisayarına indirmek için:
```bash
scp root@SUNUCU_IP:/opt/watchly/backups/watchly-2026-12-01.dump ~/Desktop/
```

Sunucu tamamen bozulursa diye ayda bir bilgisayarına indirmen iyi olur. Hetzner'in otomatik "Backups" seçeneği de (sunucu fiyatının %20'si kadar) açılabilir.

**Yedekten geri dönme** (dikkat: veritabanındaki her şeyi o günkü hale getirir):
```bash
ssh root@SUNUCU_IP
cd /opt/watchly
C="docker compose -f docker-compose.prod.yml --env-file deploy/.env"
$C stop web
$C exec -T db pg_restore -U watchly -d watchly --clean --if-exists < backups/watchly-2026-12-01.dump
$C start web
```

## Zamanlanmış görevler (otomatik)

| Ne zaman | Ne |
|---|---|
| Her gece 03:00 | Veritabanı yedeği |
| Her gece 04:00 | TMDB'de değişen film/diziler |
| Pazartesi | Haftanın popülerleri (TMDB + AniList), yeni anime ve oyunlar |
| Salı | Yeni mangalar |
| Ayın 1'i | Yeni filmler |

Liste `/etc/cron.d/watchly` dosyasında. Anahtarı girilmemiş kaynaklar hata verip atlanır, siteyi etkilemez.

## Dosyalar

| Dosya | Ne işe yarar |
|---|---|
| `docker-compose.prod.yml` | Sunucudaki servisler: veritabanı, site, Caddy (HTTPS), içe aktarıcı |
| `deploy/Caddyfile` | HTTPS ve `www` → ana adres yönlendirmesi |
| `deploy/.env` | Sunucudaki gizli ayarlar (alan adı, veritabanı şifresi, API anahtarları). Sadece sunucuda durur |
| `deploy/kurulum.sh` | İlk kurulum (sunucuda) |
| `deploy/yukle.sh` | Bilgisayardan kodu gönderir ve siteyi günceller |
| `deploy/katalog-aktar.sh` | Bilgisayardaki kataloğu sunucuya kopyalar |
| `deploy/ice-aktar.sh` | Sunucuda katalog içe aktarma (kilitli, loglu) |
| `deploy/yedekle.sh` | Veritabanı yedeği |
| `deploy/guncelle.sh` | Sunucuda siteyi yeniden derler ve başlatır |
