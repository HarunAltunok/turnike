"""KiCad 9 proje dosyasını (net sınıfları + JLCPCB uyumlu tasarım kuralları) üretir."""
import json
import sys


def nc(name, track, clearance, via_d=0.6, via_drill=0.3, prio=0):
    return {"bus_width": 12, "clearance": clearance, "diff_pair_gap": 0.25, "diff_pair_via_gap": 0.25,
            "diff_pair_width": 0.2, "line_style": 0, "microvia_diameter": 0.3, "microvia_drill": 0.1,
            "name": name, "pcb_color": "rgba(0, 0, 0, 0.000)", "priority": prio,
            "schematic_color": "rgba(0, 0, 0, 0.000)", "track_width": track, "via_diameter": via_d,
            "via_drill": via_drill, "wire_width": 6}


PRO = {
    "board": {"design_settings": {
        "defaults": {"board_outline_line_width": 0.1, "copper_line_width": 0.2, "silk_line_width": 0.15,
                     "silk_text_size_h": 1.0, "silk_text_size_v": 1.0, "silk_text_thickness": 0.15},
        "diff_pair_dimensions": [], "drc_exclusions": [],
        "rule_severities": {"lib_footprint_issues": "ignore", "lib_footprint_mismatch": "ignore",
                            "silk_overlap": "warning", "silk_over_copper": "warning"},
        "rules": {"max_error": 0.005, "min_clearance": 0.15, "min_connection": 0.15,
                  "min_copper_edge_clearance": 0.3, "min_hole_clearance": 0.25, "min_hole_to_hole": 0.25,
                  "min_microvia_diameter": 0.2, "min_microvia_drill": 0.1, "min_resolved_spokes": 1,
                  "min_silk_clearance": 0.0, "min_text_height": 0.8, "min_text_thickness": 0.12,
                  "min_through_hole_diameter": 0.2, "min_track_width": 0.15, "min_via_annular_width": 0.13,
                  "min_via_diameter": 0.5, "solder_mask_clearance": 0.0, "solder_mask_min_width": 0.0,
                  "solder_mask_to_copper_clearance": 0.0, "use_height_for_length_calcs": True},
        "track_widths": [0.0, 0.25, 0.5, 0.8, 1.5], "via_dimensions": [{"diameter": 0.0, "drill": 0.0}]}},
    "boards": [], "libraries": {"pinned_footprint_libs": [], "pinned_symbol_libs": []},
    "meta": {"filename": "gate-board.kicad_pro", "version": 3},
    "net_settings": {
        "classes": [nc("Default", 0.2, 0.15, prio=2147483647), nc("HighCurrent", 1.0, 0.25, 0.8, 0.4, prio=1), nc("Power", 0.5, 0.2, 0.6, 0.3, prio=2), nc("Supply", 0.3, 0.15, 0.6, 0.3, prio=3),
                    nc("Contact", 1.5, 0.5, 1.0, 0.5, prio=0)],
        "meta": {"version": 4}, "net_colors": None, "netclass_assignments": None,
        "netclass_patterns": [{"netclass": "Power", "pattern": "/" + p} for p in
                              ("+5V", "RD*_VOUT", "RD*_VSEL", "REL*_COIL")]
        + [{"netclass": "Supply", "pattern": "/" + p} for p in ("VBUS", "GND", "+3V3", "+3V3A")]
        + [{"netclass": "HighCurrent", "pattern": "/" + p} for p in ("VIN*", "SW_5V")]
        + [{"netclass": "Contact", "pattern": "/RLY*"}]},
    "pcbnew": {"page_layout_descr_file": ""}, "sheets": [], "text_variables": {}}

if __name__ == "__main__":
    json.dump(PRO, open(sys.argv[1], "w"), indent=2)
