#!/usr/bin/env bash
# Katalog ice aktarici (README bolum 3). Ornek:
#   deploy/ice-aktar.sh anilist:anime
#   deploy/ice-aktar.sh tmdb:movies --min-popularity=3
#   deploy/ice-aktar.sh stats
# Ayni anda iki ice aktarma calismaz (kilit). Cikti: logs/ice-aktar.log
set -uo pipefail
cd "$(dirname "$0")/.."
mkdir -p logs
exec 9>/tmp/watchly-import.lock
if ! flock -n 9; then
  echo "$(date '+%F %T') atlandi (baska bir ice aktarma calisiyor): $*" >> logs/ice-aktar.log
  exit 0
fi
{
  echo "=== $(date '+%F %T') $*"
  docker compose -f docker-compose.prod.yml --env-file deploy/.env --profile tools run --rm -T importer "$@"
  echo "=== $(date '+%F %T') bitti (kod $?)"
} 2>&1 | tee -a logs/ice-aktar.log
