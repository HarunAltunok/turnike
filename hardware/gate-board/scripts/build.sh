#!/usr/bin/env bash
# Kartı baştan üretir ve doğrular. KiCad 9 (kicad-cli + python3 pcbnew) ve Java 17+ gerekir.
#
#   ./scripts/build.sh            # şematik + PCB + otomatik yönlendirme + ERC/DRC + üretim dosyaları
#   ./scripts/build.sh export     # yalnız ERC/DRC + üretim dosyaları (elle düzenlenmiş PCB'yi bozmaz)
#
# Dikkat: tam üretim gate-board.kicad_sch ve gate-board.kicad_pcb dosyalarını yeniden yazar.
# KiCad'de elle düzenleme yaptıysanız yalnız "export" kullanın.
set -euo pipefail
cd "$(dirname "$0")/.."
PY=${KICAD_PYTHON:-python3}
FREEROUTING_JAR=${FREEROUTING_JAR:-$HOME/freerouting-1.9.0.jar}
mkdir -p fab build

if [[ "${1:-all}" != "export" ]]; then
  python3 scripts/gen_pro.py gate-board.kicad_pro
  python3 scripts/gen_sch.py gate-board.kicad_sch
  kicad-cli sch export netlist --format kicadsexpr -o build/gate-board.net gate-board.kicad_sch
  rm -f gate-board.kicad_pcb
  $PY scripts/gen_pcb.py place gate-board.kicad_pcb build/board.dsn build/gate-board.net
  # Freerouting (https://github.com/freerouting/freerouting/releases/tag/v1.9.0); başsız ortamda xvfb-run gerekir
  java -jar "$FREEROUTING_JAR" -de build/board.dsn -do build/board.ses -mp 30 -mt 1
  $PY scripts/gen_pcb.py finish gate-board.kicad_pcb build/board.ses
fi

kicad-cli sch erc --severity-all --exit-code-violations -o build/erc.rpt gate-board.kicad_sch
kicad-cli sch export netlist --format kicadsexpr -o build/gate-board.net gate-board.kicad_sch
python3 scripts/check_netlist.py build/gate-board.net
kicad-cli pcb drc --severity-error --schematic-parity --exit-code-violations -o build/drc.rpt gate-board.kicad_pcb

# Üretim dosyaları (JLCPCB)
rm -rf fab/gerber && mkdir -p fab/gerber
kicad-cli pcb export gerbers --no-protel-ext -l F.Cu,In1.Cu,In2.Cu,B.Cu,F.Paste,B.Paste,F.SilkS,B.SilkS,F.Mask,B.Mask,Edge.Cuts \
  -o fab/gerber/ gate-board.kicad_pcb
kicad-cli pcb export drill --format excellon --excellon-separate-th --generate-map --map-format gerberx2 \
  -o fab/gerber/ gate-board.kicad_pcb
(cd fab/gerber && rm -f ../gate-board-gerber.zip && zip -q ../gate-board-gerber.zip ./*)
kicad-cli pcb export pos --format csv --units mm --side front --exclude-dnp --use-drill-file-origin -o build/pos.csv gate-board.kicad_pcb
python3 scripts/gen_bom.py cpl build/pos.csv fab/cpl_jlcpcb.csv
python3 scripts/gen_bom.py bom fab
kicad-cli sch export pdf -o fab/gate-board-sematik.pdf gate-board.kicad_sch
mkdir -p fab/pdf && kicad-cli pcb export pdf --mode-separate -l F.Cu,In1.Cu,In2.Cu,B.Cu,F.SilkS,B.SilkS,Edge.Cuts -o fab/pdf/ gate-board.kicad_pcb >/dev/null 2>&1 || true
kicad-cli pcb export step --no-dnp --subst-models -o fab/gate-board.step gate-board.kicad_pcb >/dev/null 2>&1 || true
echo "Tamam: fab/ klasörü hazır"
