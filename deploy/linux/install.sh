#!/usr/bin/env bash
# Turnike servis kurulumu (Ubuntu/Debian, systemd). Docker gerekmez.
#
#   sudo ./install.sh edge  --package ./turnike-edge-<sürüm>-linux-x64 [--backup-dir /media/turnike-yedek] [--no-start]
#   sudo ./install.sh cloud --package ./turnike-cloud-<sürüm>-linux-x64 [--no-start]
#   sudo ./install.sh rollback edge|cloud
#   sudo ./install.sh uninstall edge|cloud      (veri ve yapılandırma silinmez)
#
# Yükseltmede: servis durdurulur, veritabanı dosyaları (db, -wal, -shm) zaman damgalı dizine kopyalanır,
# önceki uygulama /opt/turnike/<rol>.prev olarak saklanır. "rollback" önceki uygulamayı geri getirir;
# veri şeması geriye uyumsuz değiştiyse kopyalanan veritabanını da elle geri koymak gerekir (Master 14.3).
set -euo pipefail

die() { echo "HATA: $*" >&2; exit 1; }
info() { echo "==> $*"; }

[[ $EUID -eq 0 ]] || die "root olarak çalıştırın (sudo)."
command -v systemctl >/dev/null || die "systemd bulunamadı."

ACTION="${1:-}"; shift || true
case "$ACTION" in
  edge|cloud) ROLE="$ACTION"; ACTION=install ;;
  rollback|uninstall) ROLE="${1:-}"; shift || true ;;
  *) sed -n '2,12p' "$0"; exit 2 ;;
esac
[[ "$ROLE" == edge || "$ROLE" == cloud ]] || die "rol 'edge' veya 'cloud' olmalı."

PACKAGE=""; BACKUP_DIR=""; START=1
while [[ $# -gt 0 ]]; do
  case "$1" in
    --package) PACKAGE="$2"; shift 2 ;;
    --backup-dir) BACKUP_DIR="$2"; shift 2 ;;
    --no-start) START=0; shift ;;
    *) die "bilinmeyen seçenek: $1" ;;
  esac
done

SELF_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
UNIT="turnike-$ROLE"
APP_DIR="/opt/turnike/$ROLE"
PREV_DIR="/opt/turnike/$ROLE.prev"
ETC="/etc/turnike"
STATE="/var/lib/turnike-$ROLE"
EXE="Turnike.$( [[ $ROLE == edge ]] && echo Edge || echo Cloud )"
PORT=$( [[ $ROLE == edge ]] && echo 5080 || echo 5090 )

stop_if_running() {
  if systemctl is-active --quiet "$UNIT"; then
    info "$UNIT durduruluyor"
    systemctl stop "$UNIT"
  fi
}

snapshot_data() {
  # Servis durmuşken tüm SQLite dosyaları birlikte kopyalanır (WAL'ı ayrı bırakmak tutarsız kopya verir).
  if compgen -G "$STATE/*.db" >/dev/null; then
    local dest
    dest="$STATE/pre-upgrade-$(date -u +%Y%m%dT%H%M%SZ)"
    info "veritabanı kopyası: $dest"
    install -d -m 0750 -o turnike -g turnike "$dest"
    cp -a "$STATE"/*.db* "$dest"/
  fi
}

health() {
  local url="http://127.0.0.1:$PORT/health/live"
  for _ in $(seq 1 30); do
    if curl -fsS --max-time 2 "$url" >/dev/null 2>&1; then
      info "sağlık kontrolü başarılı: $(curl -fsS "$url")"
      return 0
    fi
    sleep 1
  done
  echo "UYARI: $url 30 sn içinde yanıt vermedi; 'journalctl -u $UNIT -n 100' ile bakın." >&2
  return 1
}

case "$ACTION" in
  install)
    [[ -n "$PACKAGE" && -x "$PACKAGE/$EXE" ]] || die "--package içinde çalıştırılabilir $EXE yok."
    if [[ -f "$PACKAGE/SHA256SUMS" ]]; then
      info "paket bütünlüğü denetleniyor"
      (cd "$PACKAGE" && sha256sum --quiet -c SHA256SUMS) || die "paket özetleri tutmuyor."
    fi

    id turnike >/dev/null 2>&1 || useradd --system --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin turnike
    install -d -m 0750 -o root -g turnike "$ETC" "$ETC/certs"
    install -d -m 0750 -o turnike -g turnike "$STATE"

    stop_if_running
    snapshot_data
    if [[ -d "$APP_DIR" ]]; then
      rm -rf "$PREV_DIR"
      mv "$APP_DIR" "$PREV_DIR"
    fi
    install -d -m 0755 "$APP_DIR"
    cp -a "$PACKAGE"/. "$APP_DIR"/
    chown -R root:root "$APP_DIR"
    chmod -R go-w "$APP_DIR"

    if [[ ! -f "$ETC/$ROLE.json" ]]; then
      install -m 0640 -o root -g turnike "$SELF_DIR/$ROLE.example.json" "$ETC/$ROLE.json"
      info "örnek yapılandırma yazıldı: $ETC/$ROLE.json (anahtarları 'turnike-tool new-key' ile üretip kimlikleri DEĞİŞTİRİN; örnek anahtarlarla Edge başlamaz)"
      START=0
    fi
    [[ -f "$ETC/$ROLE.env" ]] || install -m 0640 -o root -g turnike /dev/null "$ETC/$ROLE.env"

    install -m 0644 "$SELF_DIR/$UNIT.service" "/etc/systemd/system/$UNIT.service"
    if [[ -n "$BACKUP_DIR" ]]; then
      [[ $ROLE == edge ]] || die "--backup-dir yalnız edge için."
      install -d -m 0750 -o turnike -g turnike "$BACKUP_DIR"
      install -d -m 0755 "/etc/systemd/system/$UNIT.service.d"
      printf '[Service]\nReadWritePaths=%s\n' "$BACKUP_DIR" > "/etc/systemd/system/$UNIT.service.d/backup.conf"
      info "yedek dizini yazılabilir: $BACKUP_DIR (Edge:Backup:Directory ile aynı olmalı)"
    fi

    if command -v timedatectl >/dev/null && [[ "$(timedatectl show -p NTPSynchronized --value 2>/dev/null)" != yes ]]; then
      echo "UYARI: saat NTP ile eşitli görünmüyor. Saat güvenilmezse zaman bağımlı kararlar görevliye düşer." >&2
    fi

    systemctl daemon-reload
    systemctl enable "$UNIT" >/dev/null
    if [[ $START -eq 1 ]]; then
      systemctl start "$UNIT"
      health || true
    else
      info "servis başlatılmadı. Yapılandırmayı tamamlayıp: systemctl start $UNIT"
    fi
    ;;

  rollback)
    [[ -d "$PREV_DIR" ]] || die "önceki sürüm yok ($PREV_DIR)."
    stop_if_running
    snapshot_data
    rm -rf "$APP_DIR.failed"
    mv "$APP_DIR" "$APP_DIR.failed"
    mv "$PREV_DIR" "$APP_DIR"
    systemctl start "$UNIT"
    health || true
    info "geri dönüldü. Başarısız sürüm: $APP_DIR.failed"
    ;;

  uninstall)
    stop_if_running
    systemctl disable "$UNIT" >/dev/null 2>&1 || true
    rm -f "/etc/systemd/system/$UNIT.service"
    rm -rf "/etc/systemd/system/$UNIT.service.d"
    systemctl daemon-reload
    rm -rf "$APP_DIR" "$PREV_DIR"
    info "kaldırıldı. Veri ($STATE) ve yapılandırma ($ETC) korunur; silmek için elle kaldırın."
    ;;
esac
