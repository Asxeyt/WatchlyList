#!/usr/bin/env bash
# Veritabani yedegi -> backups/watchly-YYYY-MM-DD.dump (son 14 gun saklanir)
# Geri yukleme: deploy/KURULUM.md "Yedekten geri donme"
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p backups
FILE="backups/watchly-$(date +%F).dump"
docker compose -f docker-compose.prod.yml --env-file deploy/.env exec -T db \
  pg_dump -U watchly -d watchly -Fc > "$FILE.tmp"
mv "$FILE.tmp" "$FILE"
find backups -name 'watchly-*.dump' -mtime +14 -delete
echo "$(date '+%F %T') yedek alindi: $FILE ($(du -h "$FILE" | cut -f1))"
