"""BOM ve JLCPCB dosyaları.

  python3 gen_bom.py bom <cikti_dizini>              -> bom.csv (okunur), bom_jlcpcb.csv
  python3 gen_bom.py cpl <kicad_pos.csv> <cikti.csv> -> JLCPCB CPL (dizgi) dosyası
"""
import csv
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import design  # noqa: E402

THT = ("TerminalBlock", "Relay_THT", "PinHeader", "RJ45", "MountingHole")


def is_tht(fp):
    return any(t in fp for t in THT)


def bom(outdir):
    groups = {}
    for p in design.PARTS:
        if p["lib"].startswith(("Mechanical:", "Jumper:")):
            continue
        key = (p["value"], p["fp"], p["lcsc"], p["mpn"], p["dnp"])
        groups.setdefault(key, []).append(p)

    def refkey(r):
        import re
        m = re.match(r"([A-Z]+)(\d+)", r)
        return (m.group(1), int(m.group(2)))

    rows = sorted(groups.items(), key=lambda kv: refkey(kv[1][0]["ref"]))
    with open(os.path.join(outdir, "bom.csv"), "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["Adet", "Referanslar", "Değer", "Footprint", "LCSC", "Üretici parça no", "Montaj", "Takılır mı",
                    "Blok", "Not"])
        for (val, fp, lcsc, mpn, dnp), ps in rows:
            refs = sorted((p["ref"] for p in ps), key=refkey)
            notes = sorted({p["note"] for p in ps if p["note"]})
            w.writerow([len(ps), " ".join(refs), val, fp.split(":")[1], lcsc, mpn,
                        "THT (elle)" if is_tht(fp) else "SMD",
                        "Hayır (ağ geçidi kiti)" if dnp else "Evet", ps[0]["block"], " / ".join(notes)])
    with open(os.path.join(outdir, "bom_jlcpcb.csv"), "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["Comment", "Designator", "Footprint", "LCSC Part #"])
        for (val, fp, lcsc, mpn, dnp), ps in rows:
            if dnp:
                continue
            refs = sorted((p["ref"] for p in ps), key=refkey)
            w.writerow([val, ",".join(refs), fp.split(":")[1], lcsc])
    print("BOM:", len(rows), "satır,", sum(len(v) for v in groups.values()), "parça")


def cpl(src, dst):
    smd = {p["ref"] for p in design.PARTS if not p["dnp"]}
    with open(src) as f, open(dst, "w", newline="") as g:
        r = csv.DictReader(f)
        w = csv.writer(g)
        w.writerow(["Designator", "Mid X", "Mid Y", "Layer", "Rotation"])
        for row in r:
            if row["Ref"] not in smd:
                continue
            w.writerow([row["Ref"], row["PosX"] + "mm", row["PosY"] + "mm",
                        "Top" if row["Side"].lower().startswith("top") else "Bottom", row["Rot"]])


if __name__ == "__main__":
    if sys.argv[1] == "bom":
        bom(sys.argv[2])
    else:
        cpl(sys.argv[2], sys.argv[3])
