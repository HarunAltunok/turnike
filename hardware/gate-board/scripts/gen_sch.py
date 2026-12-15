"""design.py'deki devreden KiCad 7 şematiği (.kicad_sch) üretir.

Her pine kısa bir tel ve yerel etiket konur; bağlantılar etiket adlarıyla kurulur.
Kullanılmayan pinlere 'no connect' işareti konur. Kullanım: python3 gen_sch.py <çıktı.kicad_sch>
"""
import math
import os
import sys
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from sexp import Sym, dump, find, first  # noqa: E402
import kilib  # noqa: E402
import design  # noqa: E402

G = 2.54
NS = uuid.UUID("6f1d2a7e-3c51-4b0e-9a57-2f3d1e8c0b42")


def uid(*k):
    return str(uuid.uuid5(NS, "/".join(map(str, k))))


ROOT = uid("root")
PROJECT = "gate-board"


def snap(v):
    return round(round(v / G) * G, 4)


def text_len(s):
    return len(s) * 1.05 + 1.5


def font(size=1.27):
    return [Sym("font"), [Sym("size"), size, size]]


def outward(angle):
    return (angle + 180) % 360


def vec(angle):
    return round(math.cos(math.radians(angle))), round(math.sin(math.radians(angle)))  # y-up


def part_geometry(p):
    """Return pins with lib coords, and local bbox (in sheet units, y-down, relative to origin)."""
    pins = kilib.pins(p["lib"])
    seen = {}
    for pin in pins:
        seen.setdefault(pin["num"], pin)  # stacked pins with same number: keep first
    xs, ys = [0.0], [0.0]
    for pin in seen.values():
        net = p["pins"].get(pin["num"])
        ox, oy = vec(outward(pin["a"]))
        ex, ey = pin["x"], -pin["y"]
        L = 2 * G + (text_len(net) if net else 1)
        xs += [ex, ex + ox * L]
        ys += [ey, ey - oy * L]
        # body: pin base
        bx, by = vec(pin["a"])
        xs.append(ex + bx * pin["len"])
        ys.append(ey - by * pin["len"])
    # field text room
    return list(seen.values()), (min(xs) - 2, min(ys) - 5, max(xs) + 2, max(ys) + 5)


def prop_node(name, value, x, y, hide=False, angle=0, justify=None, pid=None):
    eff = [Sym("effects"), font()]
    if justify:
        eff.append([Sym("justify")] + [Sym(j) for j in justify])
    if hide:
        eff.append([Sym("hide"), Sym("yes")])
    return [Sym("property"), name, value, [Sym("at"), x, y, angle], eff]


def main(out):
    lib_ids = sorted({p["lib"] for p in design.PARTS} | {"power:PWR_FLAG"})
    lib_symbols = [Sym("lib_symbols")] + [kilib.flat(l) for l in lib_ids]
    pin_types = {}
    for p in design.PARTS:
        for pin in kilib.pins(p["lib"]):
            n = p["pins"].get(pin["num"])
            if n:
                pin_types.setdefault(n, set()).add(pin["type"])

    items = []
    # ----- layout: blocks in two columns, each block packs parts in rows
    order = [("power", 0), ("mcu", 0), ("relay", 1), ("sensor", 1), ("reader", 0), ("modem", 1), ("mech", 1)]
    col_w = [410, 370]
    col_x = [20.32, 20.32 + col_w[0] + 15]
    col_y = [30.48, 30.48]
    placed = []
    for bname, col in order:
        parts = [p for p in design.PARTS if p["block"] == bname]
        if not parts:
            continue
        x0, y0 = col_x[col], col_y[col]
        title_y = y0
        y = y0 + 10
        x = x0
        row_h = 0
        for p in parts:
            pins, (bx0, by0, bx1, by1) = part_geometry(p)
            w, h = bx1 - bx0, by1 - by0
            if x + w > x0 + col_w[col] - 10:
                x = x0
                y += row_h + 5
                row_h = 0
            ox, oy = snap(x - bx0), snap(y - by0)
            placed.append((p, pins, ox, oy, (bx0, by0, bx1, by1)))
            x += w + 5
            row_h = max(row_h, h)
        y_end = y + row_h + 5
        items.append([Sym("rectangle"), [Sym("start"), x0 - 5, title_y - 5], [Sym("end"), x0 + col_w[col] - 5, y_end],
                      [Sym("stroke"), [Sym("width"), 0.3], [Sym("type"), Sym("dash")]],
                      [Sym("fill"), [Sym("type"), Sym("none")]], [Sym("uuid"), uid("rect", bname)]])
        items.append([Sym("text"), design.BLOCKS[bname], [Sym("at"), x0, title_y, 0],
                      [Sym("effects"), [Sym("font"), [Sym("size"), 2.5, 2.5], Sym("bold")],
                       [Sym("justify"), Sym("left"), Sym("bottom")]], [Sym("uuid"), uid("title", bname)]])
        col_y[col] = y_end + 15

    # PWR_FLAGs: nets having power_in but no power_out
    flags = [n for n, t in sorted(pin_types.items()) if "power_in" in t and "power_out" not in t]
    fx, fy = col_x[1], col_y[1] + 10
    items.append([Sym("text"), "PWR_FLAG: ERC için güç kaynağı işaretleri", [Sym("at"), fx, fy - 8, 0],
                  [Sym("effects"), [Sym("font"), [Sym("size"), 2, 2], Sym("bold")], [Sym("justify"), Sym("left"), Sym("bottom")]],
                  [Sym("uuid"), uid("flagtitle")]])
    for i, n in enumerate(flags):
        flag_part = dict(ref=f"#FLG{i + 1:02d}", lib="power:PWR_FLAG", value="PWR_FLAG", fp="", pins={"1": n},
                         lcsc="", mpn="", note="", dnp=False, block="flags")
        pins, bb = part_geometry(flag_part)
        placed.append((flag_part, pins, snap(fx + 10 + (i % 6) * 45), snap(fy + 10 + (i // 6) * 25), bb))
    max_y = max(col_y) + 40 + (len(flags) // 6 + 1) * 25

    # ----- emit symbols, stubs, labels, no-connects
    for p, pins, X, Y, (bx0, by0, bx1, by1) in placed:
        lib = kilib.flat(p["lib"])
        is_power = p["lib"].startswith("power:")
        mech = p["lib"].startswith("Mechanical:") or p["lib"].startswith("Jumper:")
        sym = [Sym("symbol"), [Sym("lib_id"), p["lib"]], [Sym("at"), X, Y, 0], [Sym("unit"), 1],
               [Sym("exclude_from_sim"), Sym("yes" if (is_power or mech) else "no")],
               [Sym("in_bom"), Sym("no" if (is_power or mech) else "yes")], [Sym("on_board"), Sym("no" if is_power else "yes")],
               [Sym("dnp"), Sym("yes" if p.get("dnp") else "no")]]
        sym.append([Sym("uuid"), uid("sym", p["ref"])])
        vertical2 = len(pins) == 2 and all(int(pn["a"]) in (90, 270) for pn in pins)
        horizontal2 = len(pins) == 2 and all(int(pn["a"]) in (0, 180) for pn in pins)
        if vertical2:  # dikey iki uçlu: yazılar gövdenin sağında
            rx, ry, vx, vy = X + 2.54, Y - 1.27, X + 2.54, Y + 1.27
        elif horizontal2:  # yatay iki uçlu: üstte ve altta
            rx, ry, vx, vy = X - 2.54, Y - 3.81, X - 2.54, Y + 3.81
        else:
            rx, ry, vx, vy = X + bx0 + 2, Y + by0 + 3, X + bx0 + 2, Y + by1 - 3
        sym.append(prop_node("Reference", p["ref"], rx, ry, hide=is_power, justify=["left"]))
        sym.append(prop_node("Value", p["value"], vx, vy, hide=False, justify=["left"]))
        sym.append(prop_node("Footprint", p["fp"], X, Y, hide=True))
        ds = kilib.prop(p["lib"], "Datasheet")
        sym.append(prop_node("Datasheet", ds[2] if ds else "", X, Y, hide=True))
        for fname, key in (("LCSC", "lcsc"), ("MPN", "mpn"), ("Not", "note")):
            if p.get(key):
                sym.append(prop_node(fname, p[key], X, Y, hide=True))
        for pin in pins:
            sym.append([Sym("pin"), pin["num"], [Sym("uuid"), uid("pin", p["ref"], pin["num"])]])
        sym.append([Sym("instances"), [Sym("project"), PROJECT,
                                       [Sym("path"), "/" + ROOT, [Sym("reference"), p["ref"]], [Sym("unit"), 1]]]])
        items.append(sym)
        for pin in pins:
            ex, ey = round(X + pin["x"], 4), round(Y - pin["y"], 4)
            net = p["pins"].get(pin["num"])
            if not net:
                items.append([Sym("no_connect"), [Sym("at"), ex, ey], [Sym("uuid"), uid("nc", p["ref"], pin["num"])]])
                continue
            o = outward(pin["a"])
            dx, dy = vec(o)
            lx, ly = round(ex + dx * G, 4), round(ey - dy * G, 4)
            items.append([Sym("wire"), [Sym("pts"), [Sym("xy"), ex, ey], [Sym("xy"), lx, ly]],
                          [Sym("stroke"), [Sym("width"), 0], [Sym("type"), Sym("default")]],
                          [Sym("uuid"), uid("w", p["ref"], pin["num"])]])
            just = {0: ["left", "bottom"], 180: ["right", "bottom"], 90: ["left", "bottom"], 270: ["right", "bottom"]}[int(o)]
            items.append([Sym("label"), net, [Sym("at"), lx, ly, int(o)],
                          [Sym("fields_autoplaced"), Sym("yes")],
                          [Sym("effects"), font(), [Sym("justify")] + [Sym(j) for j in just]],
                          [Sym("uuid"), uid("lbl", p["ref"], pin["num"])]])

    width = col_x[1] + col_w[1] + 10
    paper = None
    for name, (pw, ph) in (("A2", (594, 420)), ("A1", (841, 594)), ("A0", (1189, 841))):
        if width <= pw and max_y <= ph:
            paper = [Sym("paper"), name]
            break
    if paper is None:
        paper = [Sym("paper"), "User", snap(width + 20), snap(max_y + 20)]
    doc = [Sym("kicad_sch"), [Sym("version"), 20250114], [Sym("generator"), "eeschema"], [Sym("generator_version"), "9.0"],
           [Sym("uuid"), ROOT], paper,
           [Sym("title_block"), [Sym("title"), "Turnike kapı kartı (gate-board)"], [Sym("date"), "2026-12-14"],
            [Sym("rev"), "B"], [Sym("company"), "Turnike"],
            [Sym("comment"), 1, "Takılabilir ESP32-S3-DevKitC-1 + 2 röle + 2 okuyucu portu + 2 sensör girişi + isteğe bağlı GSM ağ geçidi"],
            [Sym("comment"), 2, "scripts/design.py'den üretilir: elle değiştirmeden önce README'yi okuyun"]],
           lib_symbols] + items + [
        [Sym("sheet_instances"), [Sym("path"), "/", [Sym("page"), "1"]]]]
    with open(out, "w") as f:
        f.write(dump(doc) + "\n")
    print("yazıldı", out, "kağıt", paper[1:], "boyut", round(width), round(max_y))


if __name__ == "__main__":
    main(sys.argv[1])
