#!/usr/bin/env bash
# Sahaya/buluta kurulacak paketleri üretir. Docker gerekmez; çıktılar kendi içinde (self-contained) .NET taşır.
#
#   deploy/publish.sh [--version 0.2.0] [--rid linux-x64] [--rid linux-arm64] [--rid win-x64] [--sign <ssh-özel-anahtar>]
#
# Çıktı: dist/turnike-<sürüm>-<rid>/{edge,cloud,tool,install}/  ve yanında .tar.gz (Linux) / .zip (Windows).
# Her uygulama dizininde SHA256SUMS bulunur; install.sh / install.ps1 kurmadan önce doğrular.
# --sign verilirse arşivler "ssh-keygen -Y sign -n turnike-release" ile imzalanır (doğrulama: docs/PACKAGING.md).
set -euo pipefail

die() { echo "HATA: $*" >&2; exit 1; }
info() { echo "==> $*"; }

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props")"
RIDS=(); SIGN_KEY=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --version) VERSION="$2"; shift 2 ;;
    --rid) RIDS+=("$2"); shift 2 ;;
    --sign) SIGN_KEY="$2"; shift 2 ;;
    *) die "bilinmeyen seçenek: $1" ;;
  esac
done
[[ ${#RIDS[@]} -gt 0 ]] || RIDS=(linux-x64 linux-arm64 win-x64)
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.]+)?$ ]] || die "geçersiz sürüm: $VERSION"

COMMIT="$(git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo unknown)"
if [[ -n "$(git -C "$ROOT" status --porcelain 2>/dev/null)" ]]; then
  echo "UYARI: çalışma ağacında işlenmemiş değişiklik var; paket $COMMIT ile tam eşleşmez." >&2
  COMMIT="$COMMIT-dirty"
fi
DIST="$ROOT/dist"

info "panel derleniyor (Edge wwwroot)"
(cd "$ROOT/panel" && npm ci --no-audit --no-fund && npm run build:edge)

checksums() {
  local tmp; tmp="$(mktemp)"
  (cd "$1" && find . -type f -printf '%P\n' | LC_ALL=C sort | xargs -d '\n' sha256sum > "$tmp")
  mv "$tmp" "$1/SHA256SUMS"; chmod 0644 "$1/SHA256SUMS"
}

for rid in "${RIDS[@]}"; do
  out="$DIST/turnike-$VERSION-$rid"
  info "$rid → $out"
  rm -rf "$out"
  for app in Edge Cloud Tool; do
    dir="$out/$(tr '[:upper:]' '[:lower:]' <<<"$app")"
    dotnet publish "$ROOT/src/Turnike.$app/Turnike.$app.csproj" -c Release -r "$rid" --self-contained true \
      -p:Version="$VERSION" -p:SourceRevisionId="$COMMIT" -p:PublishSingleFile=false \
      -p:DebugType=none -p:GenerateDocumentationFile=false -o "$dir" --nologo -v quiet
    # Aynı panel bulutta da sunulur (bulut kipini kendisi tanır).
    if [[ "$app" == "Cloud" ]]; then
      rm -rf "$dir/wwwroot"; cp -r "$ROOT/src/Turnike.Edge/wwwroot" "$dir/wwwroot"
    fi
    # Geliştirme ayarları sahaya gitmez (dev anahtarları, bootstrap parolası).
    rm -f "$dir"/appsettings.Development.json
    checksums "$dir"
  done
  mkdir -p "$out/install"
  case "$rid" in
    win-*) cp "$ROOT"/deploy/windows/* "$out/install/" ;;
    *) cp "$ROOT"/deploy/linux/* "$out/install/"; chmod +x "$out/install/install.sh" ;;
  esac
  printf 'turnike %s\ncommit %s\nrid %s\nbuilt %s\n' "$VERSION" "$COMMIT" "$rid" "$(date -u +%FT%TZ)" > "$out/VERSION"

  case "$rid" in
    win-*) archive="$out.zip"; (cd "$DIST" && rm -f "$archive" && zip -qr "$archive" "$(basename "$out")") ;;
    *) archive="$out.tar.gz"; tar -C "$DIST" -czf "$archive" "$(basename "$out")" ;;
  esac
  (cd "$DIST" && sha256sum "$(basename "$archive")" > "$(basename "$archive").sha256")
  if [[ -n "$SIGN_KEY" ]]; then
    ssh-keygen -Y sign -f "$SIGN_KEY" -n turnike-release "$archive" >/dev/null
    info "imzalandı: $archive.sig"
  fi
  info "hazır: $archive"
done
