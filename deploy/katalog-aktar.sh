#!/usr/bin/env bash
# BILGISAYARINDAN calistir: bilgisayardaki Docker veritabanindaki KATALOGU (eserler) sunucuya kopyalar.
# Boylece saatler suren AniList/TMDB ice aktarmalarini sunucuda bastan yapmaya gerek kalmaz.
# Kullanicilar/listeler/mesajlar kopyalanmaz. Sunucudaki katalog BOS olmali (ilk kurulumdan hemen sonra).
#   bash deploy/katalog-aktar.sh root@SUNUCU_IP
set -euo pipefail
cd "$(dirname "$0")/.."
HOST="${1:?Kullanim: bash deploy/katalog-aktar.sh root@SUNUCU_IP}"
DIR=/opt/watchly
TABLES=(-t catalog_items -t catalog_titles -t catalog_external_ids -t import_state)
DUMP="$(mktemp -t watchly-katalog).dump"

echo "==> Bilgisayardaki katalog disa aktariliyor"
docker compose exec -T db psql -U watchly -d watchly -tAc "SELECT count(*) || ' eser' FROM catalog_items"
docker compose exec -T db pg_dump -U watchly -d watchly -Fc --data-only "${TABLES[@]}" > "$DUMP"
echo "    $(du -h "$DUMP" | cut -f1)"

echo "==> Sunucuya gonderiliyor"
scp "$DUMP" "$HOST:/tmp/watchly-katalog.dump"
rm -f "$DUMP"

echo "==> Sunucuda iceri aliniyor"
ssh "$HOST" bash -s <<REMOTE
set -euo pipefail
cd $DIR
C="docker compose -f docker-compose.prod.yml --env-file deploy/.env"
N=\$(\$C exec -T db psql -U watchly -d watchly -tAc "SELECT count(*) FROM catalog_items" </dev/null)
if [ "\$N" != "0" ]; then
  echo "Sunucudaki katalog bos degil (\$N eser). Ustune yazmamak icin durduruldu."; exit 1
fi
\$C exec -T db pg_restore -U watchly -d watchly --data-only --disable-triggers < /tmp/watchly-katalog.dump
\$C exec -T db psql -U watchly -d watchly -c "ANALYZE" </dev/null >/dev/null
rm -f /tmp/watchly-katalog.dump
echo "Sunucudaki katalog: \$(\$C exec -T db psql -U watchly -d watchly -tAc 'SELECT count(*) FROM catalog_items' </dev/null) eser"
REMOTE
