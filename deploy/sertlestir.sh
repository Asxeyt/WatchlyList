#!/usr/bin/env bash
# Sunucu guvenlik ayarlari. guncelle.sh ve kurulum.sh her calistiginda cagirir; tekrar calistirmak guvenlidir.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $EUID -eq 0 ]] || { echo "sertlestir.sh root ister, atlandi."; exit 0; }
export DEBIAN_FRONTEND=noninteractive

# 1) Sesli sohbet (TURN) icin gizli anahtar
touch deploy/.env && chmod 600 deploy/.env
if ! grep -qE '^TURN_SECRET=.+' deploy/.env; then
  sed -i '/^TURN_SECRET=/d' deploy/.env
  echo "TURN_SECRET=$(openssl rand -hex 32)" >> deploy/.env
  echo "    TURN anahtari uretildi (deploy/.env)."
fi

# 1b) Grup aramalari (LiveKit SFU) icin anahtarlar ve sunucunun genel IP adresi
if ! grep -qE '^LIVEKIT_API_KEY=.+' deploy/.env; then
  sed -i '/^LIVEKIT_API_KEY=/d;/^LIVEKIT_API_SECRET=/d' deploy/.env
  echo "LIVEKIT_API_KEY=API$(openssl rand -hex 6)" >> deploy/.env
  echo "LIVEKIT_API_SECRET=$(openssl rand -hex 32)" >> deploy/.env
  echo "    LiveKit anahtarlari uretildi (deploy/.env)."
fi
if ! grep -qE '^PUBLIC_IP=.+' deploy/.env; then
  ip_addr=$(ip -4 route get 1.1.1.1 2>/dev/null | awk '{for(i=1;i<=NF;i++) if($i=="src"){print $(i+1); exit}}')
  if [[ -n "${ip_addr:-}" ]]; then
    sed -i '/^PUBLIC_IP=/d' deploy/.env
    echo "PUBLIC_IP=$ip_addr" >> deploy/.env
    echo "    Sunucu IP adresi kaydedildi: $ip_addr"
  fi
fi

# 2) Guvenlik duvari: TURN ve LiveKit portlari
if command -v ufw >/dev/null; then
  ufw allow 3478/udp >/dev/null
  ufw allow 3478/tcp >/dev/null
  ufw allow 49160:49200/udp >/dev/null
  ufw allow 7881/tcp >/dev/null
  ufw allow 7882/udp >/dev/null
fi

# 3) SSH kaba kuvvet korumasi (5 yanlis denemede 1 saat ban)
if ! command -v fail2ban-server >/dev/null; then
  apt-get install -y fail2ban >/dev/null
fi
cat > /etc/fail2ban/jail.d/watchly.local <<'JAIL'
[sshd]
enabled  = true
backend  = systemd
maxretry = 5
findtime = 10m
bantime  = 1h
bantime.increment = true
JAIL
systemctl enable --now fail2ban >/dev/null 2>&1 || true
systemctl reload fail2ban >/dev/null 2>&1 || systemctl restart fail2ban >/dev/null 2>&1 || true

# 4) Ag ayarlari (SYN flood, sahte paket korumasi)
cat > /etc/sysctl.d/90-watchly.conf <<'SYS'
net.ipv4.tcp_syncookies = 1
net.ipv4.conf.all.rp_filter = 1
net.ipv4.conf.default.rp_filter = 1
net.ipv4.conf.all.accept_redirects = 0
net.ipv6.conf.all.accept_redirects = 0
net.ipv4.conf.all.send_redirects = 0
net.ipv4.conf.all.accept_source_route = 0
net.ipv4.icmp_echo_ignore_broadcasts = 1
# LiveKit (grup aramalari) icin buyuk UDP tamponlari
net.core.rmem_max = 5000000
net.core.wmem_max = 5000000
SYS
sysctl --system >/dev/null 2>&1 || true

# 5) Docker log dosyalari diski doldurmasin
if [[ ! -f /etc/docker/daemon.json ]]; then
  echo '{"log-driver":"json-file","log-opts":{"max-size":"20m","max-file":"3"}}' > /etc/docker/daemon.json
  echo "    Docker log siniri ayarlandi (bir sonraki docker yeniden basladiginda gecerli)."
fi
echo "    Guvenlik ayarlari tamam."
