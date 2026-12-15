"""Turnike kapı kartı (gate-board) devre tanımı.

Bu dosya tek doğruluk kaynağıdır: şematik (gen_sch.py) ve PCB (gen_pcb.py) buradan üretilir.
Her parça: ref, kütüphane sembolü, değer, footprint, pin->net eşlemesi, BOM alanları.
"""

PARTS = []
BLOCKS = {}  # blok adı -> başlık (şematikte kutu başlığı)

FP_R = "Resistor_SMD:R_0603_1608Metric"
FP_R1206 = "Resistor_SMD:R_1206_3216Metric"
FP_C = "Capacitor_SMD:C_0603_1608Metric"
FP_C1206 = "Capacitor_SMD:C_1206_3216Metric"
FP_LED = "LED_SMD:LED_0603_1608Metric"
FP_SOD123 = "Diode_SMD:D_SOD-123"
FP_SMA = "Diode_SMD:D_SMA"
FP_SOT23 = "Package_TO_SOT_SMD:SOT-23"
FP_JP3 = "Jumper:SolderJumper-3_P1.3mm_Bridged12_RoundedPad1.0x1.5mm_NumberLabels"
FP_TB508 = "TerminalBlock_Phoenix:TerminalBlock_Phoenix_MKDS-1,5-{n}-5.08_1x0{n}_P5.08mm_Horizontal"
FP_TB35 = "TerminalBlock_Phoenix:TerminalBlock_Phoenix_PT-1,5-{n}-3.5-H_1x0{n}_P3.50mm_Horizontal"

_cur_block = None


def block(name, title):
    global _cur_block
    _cur_block = name
    BLOCKS[name] = title


_TR = str.maketrans("ÇĞİÖŞÜçğıöşü", "CGIOSUcgiosu")


def part(ref, lib, value, fp, pins, lcsc="", mpn="", note="", dnp=False):
    # Değerler ASCII tutulur (Freerouting/üretici BOM'ları Türkçe karakterde sorun çıkarıyor)
    PARTS.append(dict(ref=ref, lib=lib, value=value.translate(_TR), fp=fp, pins=dict(pins), lcsc=lcsc, mpn=mpn,
                      note=note, dnp=dnp, block=_cur_block))


def R(ref, value, a, b, fp=FP_R, **kw):
    part(ref, "Device:R", value, fp, {"1": a, "2": b}, **kw)


def C(ref, value, a, b, fp=FP_C, **kw):
    part(ref, "Device:C", value, fp, {"1": a, "2": b}, **kw)


def LED(ref, color, anode, cathode, **kw):
    part(ref, "Device:LED", color, FP_LED, {"2": anode, "1": cathode}, **kw)


NC = None  # bağlantısız pin

# --------------------------------------------------------------------------------------------
block("power", "GÜÇ: 12-24 V giriş, sigorta, ters kutup, TVS, 5 V buck, 3,3 V LDO, USB-C")
part("J1", "Connector:Screw_Terminal_01x02", "GÜÇ 12-24V", FP_TB508.format(n=2),
     {"1": "VIN_RAW", "2": "GND"}, note="Vida klemens 5,08 mm")
part("F1", "Device:Polyfuse", "PTC 1.5A 30V", "Fuse:Fuse_1812_4532Metric", {"1": "VIN_RAW", "2": "VIN_F"},
     mpn="1812L150/33MR veya eşdeğeri")
part("D1", "Device:D_Schottky", "SS34", FP_SMA, {"2": "VIN_F", "1": "VIN"}, lcsc="C8678",
     note="Ters kutup koruması (seri Schottky)")
part("D2", "Device:D_TVS", "SMBJ28CA", "Diode_SMD:D_SMB", {"1": "VIN", "2": "GND"},
     note="Giriş darbe koruması, 24 V sistemlere uygun")
part("C1", "Device:C_Polarized", "100uF 50V", "Capacitor_SMD:CP_Elec_8x10.5", {"1": "VIN", "2": "GND"})
C("C2", "1uF 50V", "VIN", "GND", fp=FP_C1206)
part("U1", "Regulator_Switching:LM2596S-5", "LM2596S-5.0", "Package_TO_SOT_SMD:TO-263-5_TabPin3",
     {"1": "VIN", "2": "SW_5V", "3": "GND", "4": "+5V", "5": "GND"}, lcsc="C29781",
     note="5 V / 3 A buck; 4,5-40 V giriş")
part("D3", "Device:D_Schottky", "SS34", FP_SMA, {"1": "SW_5V", "2": "GND"}, lcsc="C8678")
part("L1", "Device:L", "33uH 3A", "Inductor_SMD:L_12x12mm_H8mm", {"1": "SW_5V", "2": "+5V"},
     note="Doyma akımı >= 3 A, 12x12 mm")
part("C3", "Device:C_Polarized", "220uF 16V", "Capacitor_SMD:CP_Elec_8x10.5", {"1": "+5V", "2": "GND"},
     note="Düşük ESR")
C("C4", "22uF 16V", "+5V", "GND", fp=FP_C1206)
part("J2", "Connector:USB_C_Receptacle_USB2.0_16P", "USB-C", "Connector_USB:USB_C_Receptacle_HRO_TYPE-C-31-M-12",
     {"A1": "GND", "A12": "GND", "B1": "GND", "B12": "GND", "S1": "GND",
      "A4": "VBUS", "A9": "VBUS", "B4": "VBUS", "B9": "VBUS",
      "A5": "USB_CC1", "B5": "USB_CC2", "A6": "USB_DP", "B6": "USB_DP", "A7": "USB_DN", "B7": "USB_DN",
      "A8": NC, "B8": NC}, lcsc="C165948", mpn="HRO TYPE-C-31-M-12", note="Programlama + masa üstü besleme")
R("R1", "5.1k", "USB_CC1", "GND")
R("R2", "5.1k", "USB_CC2", "GND")
part("U2", "Power_Protection:USBLC6-2SC6", "USBLC6-2SC6", "Package_TO_SOT_SMD:SOT-23-6",
     {"1": "USB_DP", "6": "USB_DP", "3": "USB_DN", "4": "USB_DN", "5": "VBUS", "2": "GND"}, lcsc="C7519",
     note="USB ESD koruması")
part("D4", "Device:D_Schottky", "SS14", FP_SMA, {"2": "VBUS", "1": "+5V"}, lcsc="C2480",
     note="USB'den 5 V raya; geri beslemeyi engeller")
part("U3", "Regulator_Linear:AMS1117-3.3", "AMS1117-3.3", "Package_TO_SOT_SMD:SOT-223-3_TabPin2",
     {"1": "GND", "2": "+3V3", "3": "+5V"}, lcsc="C6186")
C("C5", "22uF 16V", "+5V", "GND", fp=FP_C1206)
C("C6", "22uF 10V", "+3V3", "GND", fp=FP_C1206)
C("C7", "100nF", "+3V3", "GND")
R("R3", "1k", "+3V3", "LED_PWR_A")
LED("D5", "YEŞİL PWR", "LED_PWR_A", "GND")

# --------------------------------------------------------------------------------------------
block("mcu", "MCU: ESP32-S3-WROOM-1-N16R8, reset/boot, durum LED'leri, genişleme ve debug")
esp = {"1": "GND", "40": "GND", "41": "GND", "2": "+3V3", "3": "EN",
       "4": "REL1_DRV", "5": "REL2_DRV", "6": "SENS1", "7": "SENS2",
       "8": "EXP_IO15", "9": "EXP_IO16", "10": "R1_RXD", "11": "R1_TXD", "12": "R2_RXD",
       "13": "USB_DN", "14": "USB_DP", "15": NC, "16": NC, "17": "R2_TXD",
       "18": "ETH_CS", "19": "ETH_MOSI", "20": "ETH_SCLK", "21": "ETH_MISO", "22": "ETH_INT", "23": "ETH_RST",
       "24": "LED_STAT", "25": "LED_ERR", "26": NC, "27": "BOOT", "28": NC, "29": NC, "30": NC,
       "31": "R2_D0", "32": "R2_D1", "33": "EXP_IO40", "34": "EXP_IO41", "35": "EXP_IO42",
       "36": "DBG_RX", "37": "DBG_TX", "38": "R1_D1", "39": "R1_D0"}
part("U4", "RF_Module:ESP32-S3-WROOM-1", "ESP32-S3-WROOM-1-N16R8", "RF_Module:ESP32-S3-WROOM-1", esp,
     lcsc="C2913202", mpn="ESP32-S3-WROOM-1-N16R8",
     note="16 MB flash, 8 MB octal PSRAM; IO35-37 PSRAM'a ayrılmış")
C("C8", "22uF 10V", "+3V3", "GND", fp=FP_C1206)
C("C9", "100nF", "+3V3", "GND")
R("R4", "10k", "+3V3", "EN")
C("C10", "1uF", "EN", "GND")
part("SW1", "Switch:SW_Push", "RESET", "Button_Switch_SMD:SW_Push_1P1T_XKB_TS-1187A", {"1": "EN", "2": "GND"},
     lcsc="C318884")
R("R5", "10k", "+3V3", "BOOT")
part("SW2", "Switch:SW_Push", "BOOT", "Button_Switch_SMD:SW_Push_1P1T_XKB_TS-1187A", {"1": "BOOT", "2": "GND"},
     lcsc="C318884")
R("R6", "1k", "LED_STAT", "LED_STAT_A")
LED("D6", "YEŞİL DURUM", "LED_STAT_A", "GND")
R("R7", "1k", "LED_ERR", "LED_ERR_A")
LED("D7", "KIRMIZI HATA", "LED_ERR_A", "GND")
part("J3", "Connector:Conn_01x08_Pin", "GENİŞLEME", "Connector_PinHeader_2.54mm:PinHeader_1x08_P2.54mm_Vertical",
     {"1": "+3V3", "2": "EXP_IO15", "3": "EXP_IO16", "4": "EXP_IO40", "5": "EXP_IO41", "6": "EXP_IO42",
      "7": "+5V", "8": "GND"}, note="Yedek GPIO (RS-485, I2C, buzzer vb. için)")
part("J4", "Connector:Conn_01x03_Pin", "DEBUG UART0", "Connector_PinHeader_2.54mm:PinHeader_1x03_P2.54mm_Vertical",
     {"1": "GND", "2": "DBG_TX", "3": "DBG_RX"})

# --------------------------------------------------------------------------------------------
block("relay", "RÖLE ÇIKIŞLARI: 2 x kuru kontak (COM/NO/NC), turnikenin 'aç' girişine")
for n, (q, rg, rpd, k, d, rl, dl, j) in enumerate([
        ("Q1", "R8", "R9", "K1", "D8", "R10", "D9", "J5"),
        ("Q2", "R11", "R12", "K2", "D10", "R13", "D11", "J6")], start=1):
    part(q, "Transistor_FET:AO3400A", "AO3400A", FP_SOT23,
         {"1": f"REL{n}_G", "2": "GND", "3": f"REL{n}_COIL"}, lcsc="C20917")
    R(rg, "100", f"REL{n}_DRV", f"REL{n}_G")
    R(rpd, "10k", f"REL{n}_G", "GND", note="Açılışta röle kapalı kalsın")
    part(k, "Relay:SANYOU_SRD_Form_C", "SRD-05VDC-SL-C", "Relay_THT:Relay_SPDT_SANYOU_SRD_Series_Form_C",
         {"5": "+5V", "2": f"REL{n}_COIL", "1": f"RLY{n}_COM", "3": f"RLY{n}_NO", "4": f"RLY{n}_NC"},
         lcsc="C35722", note="Bobin 5 V ~72 mA; kontak 10 A (bu kartta yalnız düşük gerilim)")
    part(d, "Diode:1N4148W", "1N4148W", FP_SOD123, {"1": "+5V", "2": f"REL{n}_COIL"}, lcsc="C81598",
         note="Flyback")
    R(rl, "1k", "+5V", f"REL{n}_LED_A")
    LED(dl, f"MAVİ RÖLE{n}", f"REL{n}_LED_A", f"REL{n}_COIL")
    part(j, "Connector:Screw_Terminal_01x03", f"RÖLE{n} COM/NO/NC", FP_TB508.format(n=3),
         {"1": f"RLY{n}_COM", "2": f"RLY{n}_NO", "3": f"RLY{n}_NC"})

# --------------------------------------------------------------------------------------------
block("sensor", "GEÇİŞ SENSÖRÜ GİRİŞLERİ: 2 x optik izoleli, 5-24 V veya kuru kontak")
for n, (j, rs, ri, u, d, rp, cf) in enumerate([
        ("J7", "R14", "R15", "U5", "D12", "R16", "C11"),
        ("J8", "R17", "R18", "U6", "D13", "R19", "C12")], start=1):
    part(j, "Connector:Screw_Terminal_01x04", f"SENSÖR{n}", FP_TB35.format(n=4),
         {"1": f"SENS{n}_SRC", "2": f"SENS{n}_INP", "3": f"SENS{n}_INN", "4": "GND"},
         note="SRC=5 V kaynak (kuru kontak için), IN+, IN-, GND")
    R(rs, "220", "+5V", f"SENS{n}_SRC", fp=FP_R1206, note="Kısa devrede akım sınırı")
    R(ri, "4.7k", f"SENS{n}_INP", f"SENS{n}_LED_A", fp=FP_R1206, note="24 V'ta ~4,9 mA, 0,11 W")
    part(u, "Isolator:PC817", "PC817C", "Package_DIP:SMDIP-4_W7.62mm",
         {"1": f"SENS{n}_LED_A", "2": f"SENS{n}_INN", "3": "GND", "4": f"SENS{n}"},
         note="CTR sınıfı C (200-400 %) — 5 V girişte de güvenilir")
    part(d, "Diode:1N4148W", "1N4148W", FP_SOD123, {"1": f"SENS{n}_LED_A", "2": f"SENS{n}_INN"}, lcsc="C81598",
         note="Ters gerilim koruması")
    R(rp, "10k", "+3V3", f"SENS{n}")
    C(cf, "1nF", f"SENS{n}", "GND")

# --------------------------------------------------------------------------------------------
block("reader", "QR OKUYUCU PORTLARI: 2 x (TTL veya RS-232 UART + Wiegand D0/D1 + besleme)")
refs = iter(range(50, 70))
jps = iter(range(1, 20))
bats = iter(range(1, 20))
fuses = iter(range(2, 10))
for n, j in ((1, "J9"), (2, "J10")):
    part(j, "Connector:Screw_Terminal_01x06", f"OKUYUCU{n}", FP_TB35.format(n=6),
         {"1": f"RD{n}_VOUT", "2": "GND", "3": f"RD{n}_RXT", "4": f"RD{n}_TXT", "5": f"RD{n}_D0T", "6": f"RD{n}_D1T"},
         note="V+, GND, RX (okuyucunun TX'i), TX (okuyucunun RX'i), D0, D1")
    part(f"JP{next(jps)}", "Jumper:SolderJumper_3_Bridged12", f"OKUYUCU{n} V+ 5V|VIN", FP_JP3,
         {"1": "+5V", "2": f"RD{n}_VSEL", "3": "VIN"}, note="Varsayılan 1-2 = 5 V; 2-3 = giriş gerilimi (12/24 V)")
    part(f"F{next(fuses)}", "Device:Polyfuse", "PTC 0.5A", "Fuse:Fuse_1206_3216Metric",
         {"1": f"RD{n}_VSEL", "2": f"RD{n}_VOUT"}, note="Okuyucu besleme kısa devre koruması")
    # RX (okuyucudan karta)
    R(f"R{next(refs)}", "1k", f"RD{n}_RXT", f"RD{n}_RXC")
    part(f"D{13 + next(bats)}", "Diode:BAT54S", "BAT54S", FP_SOT23,
         {"1": "GND", "2": "+3V3", "3": f"RD{n}_RXC"}, note="5 V TTL'i 3,3 V'a kırpar")
    part(f"JP{next(jps)}", "Jumper:SolderJumper_3_Bridged12", f"OKUYUCU{n} RX TTL|232", FP_JP3,
         {"1": f"RD{n}_RXC", "2": f"R{n}_RXD", "3": f"RD{n}_RX232"}, note="Varsayılan 1-2 = TTL")
    # TX (karttan okuyucuya)
    R(f"R{next(refs)}", "100", f"R{n}_TXD", f"RD{n}_TXTTL")
    part(f"JP{next(jps)}", "Jumper:SolderJumper_3_Bridged12", f"OKUYUCU{n} TX TTL|232", FP_JP3,
         {"1": f"RD{n}_TXTTL", "2": f"RD{n}_TXT", "3": f"RD{n}_TX232"}, note="Varsayılan 1-2 = TTL")
    # Wiegand D0/D1
    for line in ("D0", "D1"):
        R(f"R{next(refs)}", "4.7k", "+5V", f"RD{n}_{line}T", note="Wiegand çekme direnci")
        R(f"R{next(refs)}", "1k", f"RD{n}_{line}T", f"R{n}_{line}")
        part(f"D{13 + next(bats)}", "Diode:BAT54S", "BAT54S", FP_SOT23,
             {"1": "GND", "2": "+3V3", "3": f"R{n}_{line}"})

part("U7", "Interface_UART:MAX3232", "MAX3232", "Package_SO:SOIC-16_3.9x9.9mm_P1.27mm",
     {"16": "+3V3", "15": "GND", "1": "RS_C1P", "3": "RS_C1N", "4": "RS_C2P", "5": "RS_C2N",
      "2": "RS_VP", "6": "RS_VN",
      "11": "R1_TXD", "14": "RD1_TX232", "13": "RD1_RXT", "12": "RD1_RX232",
      "10": "R2_TXD", "7": "RD2_TX232", "8": "RD2_RXT", "9": "RD2_RX232"},
     mpn="MAX3232ESE+ / SP3232EEN", note="RS-232 okuyucular için; TTL kullanımda da takılı kalabilir")
C("C13", "100nF", "RS_C1P", "RS_C1N")
C("C14", "100nF", "RS_C2P", "RS_C2N")
C("C15", "100nF", "RS_VP", "GND")
C("C16", "100nF", "RS_VN", "GND")
C("C17", "100nF", "+3V3", "GND")

# --------------------------------------------------------------------------------------------
block("eth", "ETHERNET (isteğe bağlı): W5500 + HR911105A — OpenJBOD rp2040 referansından")
w = {"1": "W_TXN", "2": "W_TXP", "5": "W_RXN", "6": "W_RXP",
     "4": "+3V3A", "8": "+3V3A", "11": "+3V3A", "15": "+3V3A", "17": "+3V3A", "21": "+3V3A",
     "28": "+3V3", "43": "+3V3", "44": "+3V3", "45": "+3V3",
     "3": "GND", "9": "GND", "14": "GND", "16": "GND", "19": "GND", "48": "GND", "29": "GND", "23": "GND",
     "10": "W_EXRES", "18": NC, "20": "W_TOCAP", "22": "W_1V2O",
     "30": "W_XI", "31": "W_XO",
     "32": "ETH_CS", "33": "ETH_SCLK", "34": "ETH_MISO", "35": "ETH_MOSI", "36": "ETH_INT", "37": "ETH_RST",
     "24": NC, "25": "W_LINK", "26": NC, "27": "W_ACT",
     "7": NC, "12": NC, "13": NC, "46": NC, "47": NC, "38": NC, "39": NC, "40": NC, "41": NC, "42": NC}
part("U8", "Interface_Ethernet:W5500", "W5500", "Package_QFP:LQFP-48_7x7mm_P0.5mm", w, lcsc="C32843",
     note="Kablolu ağ istenmezse U8 ve Ethernet bloğu takılmaz (DNP)")
part("J11", "turnike_gate:HR911105A", "HR911105A", "Connector_RJ:RJ45_Hanrun_HR911105A_Horizontal",
     {"1": "ETH_TXP", "2": "ETH_TXN", "3": "ETH_RDP", "4": "ETH_TCT", "5": "ETH_RCT", "6": "ETH_RDN", "7": NC,
      "8": "CHASSIS", "SH": "CHASSIS", "9": "+3V3", "10": "ETH_LED_G", "11": "ETH_LED_Y", "12": "+3V3"},
     lcsc="C12074")
part("FB1", "Device:FerriteBead_Small", "600R@100MHz", "Inductor_SMD:L_0603_1608Metric", {"1": "+3V3", "2": "+3V3A"})
C("C18", "1uF", "+3V3A", "GND")
for i in range(19, 25):
    C(f"C{i}", "100nF", "+3V3A", "GND")
C("C25", "1uF", "+3V3", "GND")
C("C26", "100nF", "+3V3", "GND")
C("C27", "100nF", "+3V3", "GND")
C("C28", "100nF", "W_1V2O", "GND")
C("C29", "4.7uF", "W_TOCAP", "GND")
R("R30", "12.4k 1%", "W_EXRES", "GND")
part("Y1", "Device:Crystal_GND24", "25MHz", "Crystal:Crystal_SMD_3225-4Pin_3.2x2.5mm",
     {"1": "W_XO", "3": "W_XI", "2": "GND", "4": "GND"}, lcsc="C9006", mpn="X322525MOB4SI")
C("C30", "18pF", "W_XI", "GND")
C("C31", "18pF", "W_XO", "GND")
R("R31", "1M", "W_XI", "W_XO")
R("R32", "4.7k", "+3V3", "ETH_CS")
R("R33", "4.7k", "+3V3", "ETH_INT")
R("R34", "4.7k", "+3V3", "ETH_RST")
R("R35", "3.3", "W_TXN", "ETH_TXN")
R("R36", "3.3", "W_TXP", "ETH_TXP")
R("R37", "3.3", "W_RXN", "ETH_RXN")
R("R38", "3.3", "W_RXP", "ETH_RXP")
R("R39", "49.9 1%", "+3V3A", "ETH_TXN")
R("R40", "49.9 1%", "+3V3A", "ETH_TXP")
R("R41", "49.9 1%", "ETH_RXP", "ETH_RCT")
R("R42", "49.9 1%", "ETH_RXN", "ETH_RCT")
R("R43", "10", "+3V3A", "ETH_TCT")
C("C32", "22nF", "ETH_TCT", "GND")
C("C33", "100nF", "ETH_RCT", "GND")
C("C34", "6.8nF", "ETH_RXP", "ETH_RDP")
C("C35", "6.8nF", "ETH_RXN", "ETH_RDN")
R("R44", "330", "ETH_LED_G", "W_LINK")
R("R45", "330", "ETH_LED_Y", "W_ACT")
C("C36", "1nF 2kV", "CHASSIS", "GND", fp=FP_C1206)
R("R46", "1M", "CHASSIS", "GND")

# --------------------------------------------------------------------------------------------
block("mech", "MEKANİK: M3 montaj delikleri")
for i in range(1, 5):
    part(f"H{i}", "Mechanical:MountingHole", "M3", "MountingHole:MountingHole_3.2mm_M3", {})


def nets():
    out = {}
    for p in PARTS:
        for pin, n in p["pins"].items():
            if n:
                out.setdefault(n, []).append((p["ref"], pin))
    return out


if __name__ == "__main__":
    refs_seen = set()
    for p in PARTS:
        assert p["ref"] not in refs_seen, p["ref"]
        refs_seen.add(p["ref"])
    ns = nets()
    for n, nodes in sorted(ns.items()):
        flag = "  <-- TEK BAĞLANTI" if len(nodes) < 2 else ""
        print(f"{n:14s} {len(nodes):3d} {' '.join(r + '.' + p for r, p in nodes)[:110]}{flag}")
    print(len(PARTS), "parça,", len(ns), "net")
