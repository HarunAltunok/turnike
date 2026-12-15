"""PCB üretimi (KiCad 9 pcbnew Python API).

Adım 1 (place): footprint'leri yükler, netleri atar, büyük parçaları sabit konumlara, küçükleri bağlı oldukları
pine en yakın boş yere yerleştirir, kart kenarı / delik / anten yasak bölgesini ekler, Specctra DSN çıkarır.
Adım 2 (finish): Freerouting'in SES çıktısını içe alır, GND dökümlerini ekler, doldurur, ipek baskı yazılarını koyar.

Kullanım (KiCad 9'un python3'ü ile):
  python3 gen_pcb.py place  <kart.kicad_pcb> <cikti.dsn> <kicad_netlist.net>
  python3 gen_pcb.py finish <kart.kicad_pcb> <girdi.ses>
"""
import os
import sys

import pcbnew

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import design  # noqa: E402
from gen_sch import uid  # noqa: E402

FPDIR = os.environ.get("KICAD9_FOOTPRINT_DIR", "/usr/share/kicad/footprints")
W, H = 130.0, 85.0
OX, OY = 100.0, 100.0  # kart sol üst köşesinin KiCad koordinatı
HOLES = [(3.5, 3.5), (W - 3.5, 3.5), (3.5, H - 3.5), (W - 3.5, H - 3.5)]
ANTENNA_KEEPOUT = (122.6, 22.0, W, 54.0)  # x0, y0, x1, y1 (kart koordinatı)

# Büyük / konumu önemli parçalar: (x, y, açı) kart koordinatında
FIXED = {
    # alt kenar: klemensler (kablo girişi dışa bakar)
    "J1": (10, 79.4, 0), "J5": (38, 79.4, 0), "J6": (59, 79.4, 0), "J7": (79, 79.5, 0), "J8": (96, 79.5, 0),
    # üst kenar: okuyucu klemensleri ve modem başlığı
    "J9": (28, 5.5, 180), "J10": (54, 5.5, 180), "J12": (97, 4.5, 90),
    # sağ: DevKit soketi; pin 1 (anten) ucu kart kenarında, USB ucu kartın ortasına bakar
    "U4": (121.5, 25, -90),
    # 5 V güç katı
    "C1": (31, 64, 90), "U1": (20, 60, -90), "D3": (19, 46, 180), "L1": (20, 35, 0), "C3": (20, 22, 180),
    # modem (ağ geçidi) güç katı
    "U9": (80, 14, 0), "D21": (89.5, 21, 0), "L2": (99, 16, 0), "C37": (112, 16.5, 90), "C38": (121.5, 16.5, 90),
    # röleler klemenslerinin üstünde (DevKit USB kablosunun geçtiği bandın altında)
    "K1": (46, 54, -90), "K2": (67, 54, -90),
    "U7": (50, 22.5, 0), "U5": (84, 67, 0), "U6": (101, 67, 0),
    "J3": (106.5, 73.5, 90),
    "H1": HOLES[0] + (0,), "H2": HOLES[1] + (0,), "H3": HOLES[2] + (0,), "H4": HOLES[3] + (0,),
}
# Bu bloklardaki küçük parçalar için arama sınırı (x0, y0, x1, y1)
REGION = {
    "power": (1, 10, 34, 74), "mcu": (58, 20, 129, 72), "relay": (31, 43, 78, 73),
    "sensor": (74, 58, 112, 74), "reader": (4, 9, 64, 44), "modem": (62, 7, 129, 22.5), "mech": (0, 0, W, H),
}
REGION_REF = {}
BLOCK_IC = {"power": ["U1"], "mcu": ["U4"], "reader": ["U7"], "modem": ["U9"], "sensor": [],
            "C3": ["L1"], "C4": ["L1"], "C2": ["U1"]}
POWER_NETS = {"GND", "+3V3", "+5V", "+3V3A", "VIN", "CHASSIS"}


def mm(v):
    return pcbnew.FromMM(v)


def V(x, y):
    return pcbnew.VECTOR2I(mm(OX + x), mm(OY + y))


def bbox_local(fp):
    """Courtyard sınır kutusu (kart koordinatı)."""
    cy = fp.GetCourtyard(pcbnew.F_CrtYd)
    bb = cy.BBox() if cy.OutlineCount() else fp.GetBoundingBox(False)
    return (pcbnew.ToMM(bb.GetLeft()) - OX, pcbnew.ToMM(bb.GetTop()) - OY,
            pcbnew.ToMM(bb.GetRight()) - OX, pcbnew.ToMM(bb.GetBottom()) - OY)


def overlaps(a, b, m=0.25):
    return not (a[2] + m <= b[0] or b[2] + m <= a[0] or a[3] + m <= b[1] or b[3] + m <= a[1])


def unconnected_names(netlist):
    """KiCad'in bağlantısız pinlere verdiği 'unconnected-(...)' net adları (şematik eşleşmesi için)."""
    from sexp import parse, find, first
    out = {}
    t = parse(open(netlist).read())
    for net in find(first(t, "nets"), "net"):
        name = first(net, "name")[1]
        if name.startswith("unconnected-"):
            for n in find(net, "node"):
                out[(first(n, "ref")[1], first(n, "pin")[1])] = name
    return out


def place(pcb_path, dsn_path, netlist):
    board = pcbnew.NewBoard(pcb_path)
    board.SetCopperLayerCount(4)  # F.Cu sinyal, In1.Cu GND düzlemi, In2.Cu sinyal/güç, B.Cu sinyal
    nets = {}
    for n in sorted(design.nets()):
        ni = pcbnew.NETINFO_ITEM(board, "/" + n)  # şematikteki yerel etiket adı: /AD
        board.Add(ni)
        nets[n] = ni

    unc = unconnected_names(netlist)
    for n in sorted(set(unc.values())):
        ni = pcbnew.NETINFO_ITEM(board, n)
        board.Add(ni)
        nets[n] = ni
    fps = {}
    for p in design.PARTS:
        lib, name = p["fp"].split(":")
        libdir = os.path.join(HERE, "..", "lib") if lib == "turnike_gate" else FPDIR
        fp = pcbnew.FootprintLoad(os.path.join(libdir, lib + ".pretty"), name)
        if p.get("dnp"):
            fp.SetDNP(True)
        fp.SetReference(p["ref"])
        fp.SetValue(p["value"])
        fp.SetFPIDAsString(p["fp"])
        fp.SetPath(pcbnew.KIID_PATH("/" + uid("sym", p["ref"])))
        fp.SetSheetname("/")
        fp.SetSheetfile("gate-board.kicad_sch")
        for key, label in (("lcsc", "LCSC"), ("mpn", "MPN")):
            if p.get(key):
                f = pcbnew.PCB_FIELD(fp, fp.GetNextFieldId(), label)
                f.SetText(p[key])
                f.SetVisible(False)
                f.SetLayer(pcbnew.F_Fab)
                fp.AddField(f)
        for pad in fp.Pads():
            n = p["pins"].get(pad.GetNumber())
            if n:
                pad.SetNet(nets[n])
            elif (p["ref"], pad.GetNumber()) in unc:
                pad.SetNet(nets[unc[(p["ref"], pad.GetNumber())]])
        fp.Reference().SetTextSize(pcbnew.VECTOR2I(mm(0.8), mm(0.8)))
        fp.Reference().SetTextThickness(mm(0.12))
        fp.Value().SetVisible(False)
        if any(k in p["fp"] for k in ("0603", "SOD-123", ":SOT-23", "SolderJumper", "1206", "3225")):
            # küçük pasiflerin ref yazısı dizgi çizimine (F.Fab); ipek baskıda pad'lerle çakışmasın
            fp.Reference().SetLayer(pcbnew.F_Fab)
        if p["ref"].startswith("H"):
            fp.Reference().SetVisible(False)
        board.Add(fp)
        fps[p["ref"]] = fp

    occupied = []
    for ref, (x, y, a) in FIXED.items():
        fp = fps[ref]
        fp.SetOrientationDegrees(a)
        fp.SetPosition(V(x, y))
        occupied.append(bbox_local(fp))
    occupied.append(ANTENNA_KEEPOUT)

    # Pad konumları: küçük parçaları bağlı oldukları pine yakın koy
    def pad_targets(ref):
        p = next(pp for pp in design.PARTS if pp["ref"] == ref)
        sig, pw = [], []
        for n in set(v for v in p["pins"].values() if v):
            for r2, pin in design.nets()[n]:
                if r2 == ref or r2 not in placed:
                    continue
                for pad in fps[r2].Pads():
                    if pad.GetNumber() == pin:
                        pos = pad.GetPosition()
                        pt = (pcbnew.ToMM(pos.x) - OX, pcbnew.ToMM(pos.y) - OY)
                        (pw if n in POWER_NETS else sig).append(pt)
        if sig:
            return sig
        # yalnız güç netine bağlı parça (dekuplaj): blok entegresinin en az sahiplenilmiş güç pinine koy
        ics = BLOCK_IC.get(ref) or BLOCK_IC.get(p["block"], [])
        best = None
        for n in set(v for v in p["pins"].values() if v and v != "GND"):
            for r2, pin in design.nets()[n]:
                if r2 in ics:
                    key = (r2, pin)
                    if best is None or claims.get(key, 0) < claims.get(best, 0):
                        best = key
        if best:
            claims[best] = claims.get(best, 0) + 1
            pad = next(pd for pd in fps[best[0]].Pads() if pd.GetNumber() == best[1])
            pos = pad.GetPosition()
            return [(pcbnew.ToMM(pos.x) - OX, pcbnew.ToMM(pos.y) - OY)]
        return pw

    placed = set(FIXED)
    claims = {}
    order = [p for p in design.PARTS if p["ref"] not in FIXED]
    # ağır bağlantılı olanlar önce (dirençler/kondansatörler en son)
    for p in order:
        ref = p["ref"]
        fp = fps[ref]
        reg = REGION_REF.get(ref, REGION[p["block"]])
        targets = pad_targets(ref)
        if targets:
            tx = sum(t[0] for t in targets) / len(targets)
            ty = sum(t[1] for t in targets) / len(targets)
        else:
            tx, ty = (reg[0] + reg[2]) / 2, (reg[1] + reg[3]) / 2
        best = None
        step = 0.5
        for ring in range(0, 120):
            cands = []
            r = ring * step
            if ring == 0:
                cands = [(tx, ty)]
            else:
                k = ring * 8
                for i in range(k):
                    import math
                    ang = 2 * math.pi * i / k
                    cands.append((tx + r * math.cos(ang), ty + r * math.sin(ang)))
            for cx, cy in cands:
                cx, cy = round(cx * 4) / 4, round(cy * 4) / 4
                for a in (0, 90):
                    fp.SetOrientationDegrees(a)
                    fp.SetPosition(V(cx, cy))
                    bb = bbox_local(fp)
                    if bb[0] < max(reg[0], 0.8) or bb[1] < max(reg[1], 0.8) or bb[2] > min(reg[2], W - 0.8) \
                            or bb[3] > min(reg[3], H - 0.8):
                        continue
                    if any(overlaps(bb, o) for o in occupied):
                        continue
                    best = (cx, cy, a, bb)
                    break
                if best:
                    break
            if best:
                break
        if not best:
            raise SystemExit(f"{ref} için yer bulunamadı (blok {p['block']})")
        cx, cy, a, bb = best
        fp.SetOrientationDegrees(a)
        fp.SetPosition(V(cx, cy))
        occupied.append(bb)
        placed.add(ref)

    # kart kenarı
    pts = [(0, 0), (W, 0), (W, H), (0, H)]
    for i in range(4):
        s = pcbnew.PCB_SHAPE(board, pcbnew.SHAPE_T_SEGMENT)
        s.SetStart(V(*pts[i]))
        s.SetEnd(V(*pts[(i + 1) % 4]))
        s.SetLayer(pcbnew.Edge_Cuts)
        s.SetWidth(mm(0.1))
        board.Add(s)

    # anten altı bakır yasak alanı (her iki katman)
    za = pcbnew.ZONE(board)
    za.SetIsRuleArea(True)
    za.SetDoNotAllowTracks(True)
    za.SetDoNotAllowVias(True)
    za.SetDoNotAllowPads(False)
    za.SetDoNotAllowCopperPour(True)
    za.SetDoNotAllowFootprints(False)
    ls = pcbnew.LSET()
    ls.AddLayer(pcbnew.F_Cu)
    ls.AddLayer(pcbnew.In1_Cu)
    ls.AddLayer(pcbnew.In2_Cu)
    ls.AddLayer(pcbnew.B_Cu)
    za.SetLayerSet(ls)
    x0, y0, x1, y1 = ANTENNA_KEEPOUT
    ol = za.Outline()
    ol.NewOutline()
    for x, y in ((x0, y0), (x1, y0), (x1, y1), (x0, y1)):
        ol.Append(mm(OX + x), mm(OY + y))
    za.SetZoneName("ANTEN_YASAK")
    board.Add(za)

    gnd_zone(board, pcbnew.In1_Cu, nets["GND"])
    pcbnew.ZONE_FILLER(board).Fill(board.Zones())
    pcbnew.SaveBoard(pcb_path, board)
    board = pcbnew.LoadBoard(pcb_path)
    # Freerouting yuvarlamada sınırda kalmasın diye yönlendirmeye 0,01 mm fazladan boşlukla gönder (dosyaya yazılmaz)
    for nc in board.GetDesignSettings().m_NetSettings.GetNetclasses().values():
        nc.SetClearance(nc.GetClearance() + mm(0.01))
    dflt = board.GetDesignSettings().m_NetSettings.GetDefaultNetclass()
    dflt.SetClearance(dflt.GetClearance() + mm(0.01))
    ok = pcbnew.ExportSpecctraDSN(board, dsn_path)
    print("yerleşim tamam, DSN:", ok)


def add_text(board, txt, x, y, size=1.2, layer=pcbnew.F_SilkS, angle=0, bold=False):
    t = pcbnew.PCB_TEXT(board)
    t.SetText(txt)
    t.SetPosition(V(x, y))
    t.SetLayer(layer)
    t.SetTextSize(pcbnew.VECTOR2I(mm(size), mm(size)))
    t.SetTextThickness(mm(size * (0.2 if bold else 0.15)))
    t.SetTextAngleDegrees(angle)
    if layer == pcbnew.B_SilkS:
        t.SetMirrored(True)
    board.Add(t)


def gnd_zone(board, layer, net):
    z = pcbnew.ZONE(board)
    z.SetLayer(layer)
    z.SetNet(net)
    z.SetLocalClearance(mm(0.3))
    z.SetMinThickness(mm(0.25))
    z.SetPadConnection(pcbnew.ZONE_CONNECTION_THERMAL)
    z.SetThermalReliefGap(mm(0.4))
    z.SetThermalReliefSpokeWidth(mm(0.5))
    z.SetIslandRemovalMode(pcbnew.ISLAND_REMOVAL_MODE_ALWAYS)
    z.SetAssignedPriority(0)
    ol = z.Outline()
    ol.NewOutline()
    for x, y in ((0.3, 0.3), (W - 0.3, 0.3), (W - 0.3, H - 0.3), (0.3, H - 0.3)):
        ol.Append(mm(OX + x), mm(OY + y))
    z.SetZoneName("GND_" + board.GetLayerName(layer).replace(".Cu", ""))
    if layer == pcbnew.In1_Cu:
        z.SetAssignedPriority(1)
    board.Add(z)


def finish(pcb_path, ses_path):
    board = pcbnew.LoadBoard(pcb_path)
    if ses_path != "-":
        ok = pcbnew.ImportSpecctraSES(board, ses_path)
        print("SES içe alındı:", ok)
    # Not: finish yalnız place çıktısına bir kez uygulanır (build.sh sırası); ikinci kez çalıştırmayın.
    gnd = board.FindNet("/GND")
    for layer in (pcbnew.F_Cu, pcbnew.In2_Cu, pcbnew.B_Cu):
        gnd_zone(board, layer, gnd)

    # ipek baskı: klemens etiketleri (kart kenarına yakın)
    labels = {
        "J1": ["+12-24V", "GND"], "J5": ["COM", "NO", "NC"], "J6": ["COM", "NO", "NC"],
        "J7": ["5V", "IN+", "IN-", "GND"], "J8": ["5V", "IN+", "IN-", "GND"],
    }
    for ref, names in labels.items():
        x, y, _ = FIXED[ref]
        pitch = 5.08 if ref in ("J1", "J5", "J6") else 3.5
        for i, n in enumerate(names):
            add_text(board, n, x + i * pitch, y - 7.2 if pitch > 4 else y - 5.0, size=0.9)
    titles = {"J1": "GÜÇ", "J5": "RÖLE 1 (GİRİŞ)", "J6": "RÖLE 2 (ÇIKIŞ)", "J7": "SENSÖR 1", "J8": "SENSÖR 2"}
    for ref, t in titles.items():
        x, y, _ = FIXED[ref]
        n = len(labels[ref])
        pitch = 5.08 if ref in ("J1", "J5", "J6") else 3.5
        add_text(board, t, x + (n - 1) * pitch / 2, y - (9.0 if pitch > 4 else 6.6), size=1.0, bold=True)
    for ref, t in (("J9", "OKUYUCU 1"), ("J10", "OKUYUCU 2")):
        x, y, _ = FIXED[ref]
        for i, n in enumerate(["V+", "GND", "RX", "TX", "D0", "D1"]):
            add_text(board, n, x - i * 3.5, y + 5.0, size=0.9)
        add_text(board, t, x - 8.75, y + 6.6, size=1.0, bold=True)
    x, y, _ = FIXED["J12"]
    for i, n in enumerate(["VIN", "5V", "4V", "4V", "GND", "GND", "RX", "TX", "KEY", "ST"]):
        add_text(board, n, x + i * 2.54, y + 2.8, size=0.8, angle=90)
    add_text(board, "GSM MODEM (AG GECIDI)", x + 11.4, y + 6.4, size=0.9, bold=True)
    add_text(board, "TURNIKE GATE-BOARD rev B", 60, 44.5, size=1.5, bold=True, layer=pcbnew.B_SilkS)
    add_text(board, "ESP32-S3 / 2 hat / 12-24V DC", 60, 47, size=1.0, layer=pcbnew.B_SilkS)
    add_text(board, "DUSUK GERILIM: rolelere sebeke (220V) BAGLAMAYIN", 60, 49.5, size=1.0, layer=pcbnew.B_SilkS)

    # dizgi (CPL) koordinatları kartın sol alt köşesine göre
    board.GetDesignSettings().SetAuxOrigin(V(0, H))
    filler = pcbnew.ZONE_FILLER(board)
    filler.Fill(board.Zones())
    pcbnew.SaveBoard(pcb_path, board)
    print("bitti")


if __name__ == "__main__":
    if sys.argv[1] == "place":
        place(sys.argv[2], sys.argv[3], sys.argv[4])
    else:
        finish(sys.argv[2], sys.argv[3])
