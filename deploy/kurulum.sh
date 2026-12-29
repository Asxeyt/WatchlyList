#!/usr/bin/env bash
# Watchly - sunucu ilk kurulum (Ubuntu 22.04 / 24.04, root olarak calistirin)
#   cd /opt/watchly && bash deploy/kurulum.sh
# Tekrar calistirmak guvenlidir: eksikleri tamamlar, siteyi gunceller.
set -euo pipefail
cd "$(dirname "$0")/.."
APP_DIR="$(pwd)"

if [[ $EUID -ne 0 ]]; then echo "root olarak calistirin (sudo bash deploy/kurulum.sh)"; exit 1; fi

echo "==> Paketler (Docker, guvenlik duvari, otomatik guvenlik guncellemeleri)"
export DEBIAN_FRONTEND=noninteractive
apt-get update -y
apt-get install -y docker.io docker-compose-v2 ufw unattended-upgrades cron
systemctl enable --now docker cron

echo "==> Guvenlik duvari: sadece SSH, HTTP, HTTPS acik"
ufw allow OpenSSH >/dev/null
ufw allow 80/tcp >/dev/null
ufw allow 443/tcp >/dev/null
ufw allow 443/udp >/dev/null
ufw --force enable

echo "==> Takas alani (RAM yetmezse diye 2 GB)"
if ! swapon --show | grep -q .; then
  fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
  grep -q '/swapfile' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi

echo "==> Ayar dosyasi (deploy/.env)"
if [[ ! -f deploy/.env ]]; then
  cp deploy/.env.example deploy/.env
fi
chmod 600 deploy/.env
if ! grep -qE '^POSTGRES_PASSWORD=.+' deploy/.env; then
  PW="$(openssl rand -hex 24)"
  sed -i "s/^POSTGRES_PASSWORD=.*/POSTGRES_PASSWORD=$PW/" deploy/.env
  echo "    Veritabani sifresi uretildi (deploy/.env)."
fi
# Alan adi komutla verildiyse (DOMAIN=site.com bash deploy/kurulum.sh) ayara yaz
if [[ -n "${DOMAIN:-}" ]]; then
  D="${DOMAIN#http://}"; D="${D#https://}"; D="${D#www.}"; D="${D%%/*}"
  sed -i "s/^DOMAIN=.*/DOMAIN=$D/" deploy/.env
fi
if grep -qE '^DOMAIN=(ornek\.com)?$' deploy/.env; then
  echo
  echo "!!  deploy/.env icinde DOMAIN satirini kendi alan adinla doldur, sonra bu scripti tekrar calistir:"
  echo "    nano $APP_DIR/deploy/.env"
  exit 1
fi

mkdir -p backups logs importer/data

echo "==> Guvenlik ayarlari (TURN, fail2ban, ag)"
bash deploy/sertlestir.sh

echo "==> Zamanlanmis gorevler (yedek + katalog guncellemeleri)"
cat > /etc/cron.d/watchly <<CRON
SHELL=/bin/bash
PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
# Her gece 03:00 veritabani yedegi (son 14 gun saklanir)
0 3 * * *   root  $APP_DIR/deploy/yedekle.sh >> $APP_DIR/logs/yedek.log 2>&1
# Katalog guncellemeleri (anahtari olmayan kaynaklar hata verip atlanir)
0 4 * * *   root  $APP_DIR/deploy/ice-aktar.sh tmdb:changes --days=1
30 4 * * 1  root  $APP_DIR/deploy/ice-aktar.sh tmdb:trending
45 4 * * 1  root  $APP_DIR/deploy/ice-aktar.sh anilist:trending
0 5 * * 1   root  $APP_DIR/deploy/ice-aktar.sh anilist:anime
0 6 * * 2   root  $APP_DIR/deploy/ice-aktar.sh anilist:manga
30 5 * * 1  root  $APP_DIR/deploy/ice-aktar.sh igdb:games
0 6 1 * *   root  $APP_DIR/deploy/ice-aktar.sh tmdb:movies
CRON
chmod 644 /etc/cron.d/watchly
chmod +x deploy/*.sh

echo "==> Site derleniyor ve baslatiliyor (ilk sefer birkac dakika surer)"
docker compose -f docker-compose.prod.yml --env-file deploy/.env up -d --build --remove-orphans
docker image prune -f >/dev/null

DOMAIN="$(grep -E '^DOMAIN=' deploy/.env | cut -d= -f2)"
echo
echo "Tamam. Site: https://$DOMAIN"
echo "(DNS yeni ayarlandiysa HTTPS sertifikasi birkac dakika icinde alinir.)"
echo "Durum:  docker compose -f docker-compose.prod.yml --env-file deploy/.env ps"
echo "Loglar: docker compose -f docker-compose.prod.yml --env-file deploy/.env logs -f web caddy"
