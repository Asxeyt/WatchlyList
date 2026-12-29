#!/usr/bin/env bash
# Yeni kodu yukledikten sonra (deploy/yukle.sh bunu otomatik calistirir): siteyi yeniden derle ve baslat.
# Veritabani ve kullanicilar korunur; sema degisiklikleri site acilirken otomatik uygulanir.
set -euo pipefail
cd "$(dirname "$0")/.."
chmod +x deploy/*.sh
bash deploy/sertlestir.sh
docker compose -f docker-compose.prod.yml --env-file deploy/.env build web importer
docker compose -f docker-compose.prod.yml --env-file deploy/.env up -d --remove-orphans
# Caddyfile / livekit.yaml degistiyse ilgili konteyneri yeniden olustur (tek dosya baglamalari eski kopyada kalir)
for pair in "caddy:deploy/Caddyfile" "livekit:deploy/livekit.yaml"; do
  svc=${pair%%:*}; file=${pair#*:}; stamp=".deploy-${svc}.sha"
  sum=$(sha256sum "$file" | cut -d' ' -f1)
  if [[ "$(cat "$stamp" 2>/dev/null)" != "$sum" ]]; then
    docker compose -f docker-compose.prod.yml --env-file deploy/.env up -d --force-recreate --no-deps "$svc"
    echo "$sum" > "$stamp"
  fi
done
docker image prune -f >/dev/null
echo "Guncellendi."
