#!/usr/bin/env bash
# BILGISAYARINDAN calistir: kodu sunucuya gonderir ve siteyi gunceller.
#   bash deploy/yukle.sh root@SUNUCU_IP           # kodu gonder + guncelle
#   bash deploy/yukle.sh root@SUNUCU_IP --ilk alanadin.com   # ilk kurulum (deploy/kurulum.sh calisir)
set -euo pipefail
cd "$(dirname "$0")/.."
HOST="${1:?Kullanim: bash deploy/yukle.sh root@SUNUCU_IP [--ilk alanadin.com]}"
MODE="${2:-}"
DOMAIN_ARG="${3:-}"
DIR=/opt/watchly

ssh "$HOST" "mkdir -p $DIR"
rsync -az --delete \
  --exclude '.git/' --exclude 'bin/' --exclude 'obj/' --exclude '.DS_Store' \
  --exclude 'deploy/.env' --exclude 'importer/.env' --exclude 'backups/' --exclude 'logs/' \
  --exclude 'importer/data/*.gz' --exclude '*.db' --exclude '.keys/' \
  --exclude '*.zip' --exclude 'node_modules/' --exclude '.claude/' --exclude '.deploy-*.sha' \
  ./ "$HOST:$DIR/"

if [[ "$MODE" == "--ilk" ]]; then
  ssh -t "$HOST" "cd $DIR && DOMAIN='$DOMAIN_ARG' bash deploy/kurulum.sh"
else
  ssh -t "$HOST" "cd $DIR && bash deploy/guncelle.sh"
fi
