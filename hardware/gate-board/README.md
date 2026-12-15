# Turnike kapı kartı (gate-board) — rev B

Bir turnikenin **iki yönünü** (giriş + çıkış) yöneten taşıyıcı kart. Üstüne **ESP32-S3-DevKitC-1** takılır.
Okuyucudan gelen QR'ı alır, karar verir, turnikenin "aç" girişine kuru kontak verir ve geçiş sensörünün teyidini
kaydeder. **Her kart ağ geçidi olabilir:** GSM/4G modem kartı takılan kart sahadaki kapıların buluta çıkışı olur.

> **Durum:** Tasarım taslağı (rev B). Şematik ERC 0 ihlal, PCB DRC 0 hata; **hiç üretilmedi, hiç denenmedi.**
> Gerçek turnike ve okuyucu markası hâlâ belli değil. Girişler bu yüzden esnek tutuldu; aşağıdaki varsayımlar
> sahada doğrulanmadan seri üretime geçilmemeli.

![PCB üst görünüm](img/pcb-top.png)

- Kart: **130 × 85 mm, 4 katman** (F.Cu sinyal · In1 GND düzlemi · In2 sinyal + GND · B.Cu sinyal), 4 × M3 delik.
- Kenarlar: üstte iki okuyucu klemensi ve modem başlığı; altta güç, iki röle ve iki sensör klemensi; sağda DevKit'in
  anteni (altında bakır yok).
- İz görünümü: [img/pcb-izler.png](img/pcb-izler.png) · şematik: [img/sematik.png](img/sematik.png),
  [fab/gate-board-sematik.pdf](fab/gate-board-sematik.pdf)

## rev A → rev B

| Değişiklik | Neden |
|---|---|
| Lehimli ESP32-S3-WROOM modülü yerine **takılabilir ESP32-S3-DevKitC-1** (2 × 1x22 dişi soket) | Arızada kart değil DevKit değişir; programlama/USB DevKit üstünde; montaj kolaylaşır. |
| **Ethernet (W5500 + RJ45) çıkarıldı** | Kapılar Wi-Fi ile konuşuyor; kurumda sorun çıkarsa ayrı Ethernet anahtarı ile çözülecek. |
| **USB-C, AMS1117, RESET/BOOT tuşları, debug başlığı çıkarıldı** | Hepsi DevKit'te zaten var. 3,3 V artık DevKit'in regülatöründen geliyor. |
| **GSM/4G modem yuvası** (başlık + ayrı 4 V / 3 A buck + PWRKEY + besleme kesme) eklendi, **varsayılan takılmaz** | Herhangi bir kart, modem takılarak ağ geçidine dönüşür. |
| Giriş sigortası 2,5 A, ters kutup diyodu SS54 (5 A) | Modemli kartta 12 V girişte ~2 A tepe akım. |

**Mimari:** kapılar sahadaki Wi-Fi ağı üzerinden konuşur, bilet listesi her kartın belleğinde (PSRAM) tutulur.
Modem takılı kart buluta tek çıkış noktasıdır. Firmware tarafı (hangi kartın ağ geçidi olduğu, liste dağıtımı)
ayrı iş; bu kart her rolü donanım olarak taşır.

## Kartta ne var

| Blok | İçerik |
|---|---|
| Güç | 12–24 V DC vida klemens, 2,5 A PTC, SS54 ters kutup, SMBJ28CA TVS, LM2596S-5.0 (5 V / 3 A). DevKit'e 5 V bir SS14 diyot üzerinden gider. |
| MCU | ESP32-S3-DevKitC-1-**N16R8** soketi, yeşil/kırmızı durum LED'i, 8 pinli genişleme başlığı (3V3, IO15, IO16, IO41, IO42, 5V, GND) |
| Röle ×2 | SRD-05VDC-SL-C, AO3400A sürücü, flyback diyot, LED, COM/NO/NC klemens |
| Sensör girişi ×2 | PC817C optokuplör; 5–24 V aktif sinyal veya kuru kontak (kart 5 V kaynağı verir) |
| Okuyucu portu ×2 | V+ (5 V veya giriş gerilimi, 0,5 A PTC), GND, RX, TX, D0, D1. RX/TX lehim köprüsüyle TTL veya RS-232 (MAX3232); D0/D1 Wiegand. |
| GSM ağ geçidi (takılmaz) | 10 pin başlık (J12), LM2596S-ADJ 4,0 V / 3 A + 2 × 470 µF, PWRKEY açık-drain sürücü, STATUS girişi, GPIO ile modem beslemesini kesme |

Kart başına 2 hat olmasının nedeni değişmedi: bir kart = bir turnike (giriş + çıkış yönü), arıza alanı küçük,
okuyucu kabloları kısa.

### DevKit soketi

- Espressif'in kendi KiCad kütüphanesindeki `ESP32-S3-DevKitC` footprint'i iki sıra arasını **22,86 mm** veriyor;
  piyasadaki bazı DevKitC-1 klonlarının **25,4 mm** olduğu bildiriliyor. Soketin sağ sırasında **iki aralık için de
  delik var** (aynı numaralı delikler birbirine bağlı). Hangi DevKit alınırsa onun sırasına soket lehimlenir.
- **Anten** kartın sağ kenarına bakar ve altına bakır dökülmedi. **USB uçları** kartın ortasına bakar; USB kablosunun
  geçtiği bantta yüksek parça (röle, elektrolitik) yok. Sahada güncelleme yine de OTA ile yapılmalı.
- DevKit soket yüksekliğinde (~8,5 mm) durur; altına parça konmadı.
- DevKit kendi USB'sine takılıyken kart beslenmiyorsa DevKit çalışır, röle/okuyucu çalışmaz (SS14 geri beslemeyi
  engeller). Programlama için bu yeterli.

## Pin haritası (firmware için)

| GPIO | Görev | GPIO | Görev |
|---|---|---|---|
| IO4 | Röle 1 (giriş) — yüksek = çek | IO17 / IO18 | Okuyucu 1 RX / TX (**UART1**) |
| IO5 | Röle 2 (çıkış) | IO8 / IO9 | Okuyucu 2 RX / TX (**UART2**) |
| IO6 | Sensör 1 — aktif **düşük** | IO1 / IO2 | Okuyucu 1 Wiegand D0 / D1 |
| IO7 | Sensör 2 — aktif düşük | IO39 / IO40 | Okuyucu 2 Wiegand D0 / D1 |
| IO47 | Yeşil durum LED'i | IO10 / IO11 | Modem: ESP TX → modem RX / modem TX → ESP RX (**UART0**, GPIO matrisi ile) |
| IO21 | Kırmızı hata LED'i | IO12 | Modem PWRKEY (yüksek = PWRKEY'i GND'ye çek) |
| IO14 | Modem beslemesini kes (yüksek = kapalı) | IO13 | Modem STATUS (giriş) |
| IO15, IO16, IO41, IO42 | Genişleme başlığı | IO19 / IO20 | DevKit USB (konsol) |

Kullanılmayanlar: IO0, IO3, IO45, IO46 (strapping), IO35–37 (N16R8'de PSRAM), IO38 ve IO48 (DevKitC-1'in RGB
LED'i sürüme göre bunlardan birinde), IO43/44 (DevKit'in USB-UART köprüsü).

### UART çakışması ve çözümü

ESP32-S3'te 3 UART var. UART1 ve UART2 iki okuyucuda. Modem **UART0**'ı kullanıyor, ama DevKit'in UART0 pinleri
(IO43/IO44) DevKit üzerindeki USB-UART köprüsüne bağlı; modem oraya bağlansaydı köprüyle çakışırdı. Bu yüzden:

- UART0, ESP32-S3'ün GPIO matrisiyle **IO10/IO11'e** yönlendirilir (`uart_set_pin(UART_NUM_0, 10, 11, ...)`).
- Konsol ve log **DevKit'in yerel USB portuna** (USB-Serial-JTAG, IO19/20) alınır:
  `CONFIG_ESP_CONSOLE_USB_SERIAL_JTAG=y`. Açılışta ROM mesajları yine IO43'ten çıkar, modeme gitmez.
- Böylece her kart iki okuyucu **ve** modemi aynı anda taşır; ağ geçidi kartı okuyucu portundan vazgeçmez.

## GSM modem (ağ geçidi kiti)

Modem bloğu (J12, U9, L2, C37–C40, D20–D22, Q3, R70–R78) varsayılan **takılmaz** (BOM'da "Hayır (ağ geçidi kiti)").
Ağ geçidi yapılacak kartta bunlar lehimlenir ve modem kartı J12'ye kabloyla bağlanır.

| J12 pini | Etiket | Anlamı |
|---|---|---|
| 1 | VIN | Giriş gerilimi (12/24 V) — kendi regülatörü olan modem kartları için |
| 2 | 5V | Kartın 5 V rayı — 5 V girişli modem kartları için (**2 A darbeleri 5 V rayını zorlar; tercih etmeyin**) |
| 3, 4 | 4V | Ayrı buck'tan 4,0 V — çıplak SIM7600/A7670 modülünün VBAT'ı için |
| 5, 6 | GND | |
| 7 | RX | Modemin RX'ine (ESP'den çıkış, 3,3 V) |
| 8 | TX | Modemin TX'inden (3,3 veya 5 V; 1 kΩ + BAT54S ile 3,3 V'a kırpılır) |
| 9 | KEY | Modemin PWRKEY'ine (açık-drain, GND'ye çeker) |
| 10 | ST | Modemin STATUS çıkışından (isteğe bağlı) |

Varsayım: modem kartının UART'ı **3,3 V TTL** kabul eder (piyasadaki SIM7600/A7670 kartlarının çoğunda seviye
dönüştürücü var). 1,8 V UART'lı çıplak modül kullanılırsa araya seviye dönüştürücü gerekir.

## Bağlantı örnekleri

- **Röle → turnike:** `COM` ve `NO` turnike denetleyicisinin "giriş aç" (veya "çıkış aç") düğme girişine.
  Firmware darbe süresini (tipik 200–500 ms) ayarlar.
- **Sensör, kuru kontak:** kontağın bir ucu `5V`, diğeri `IN+`; `IN−` ile `GND` arasına köprü tel.
- **Sensör, 12/24 V aktif çıkış:** sinyal `IN+`, turnikenin toprağı `IN−`. (Yalıtım korunur.)
- **Okuyucu, TTL (GM67 vb.):** V+ köprüsü 5 V (varsayılan), RX/TX köprüleri TTL (varsayılan). Okuyucunun TX'i
  kartın `RX` ucuna.
- **Okuyucu, RS-232:** RX ve TX lehim köprülerinin (okuyucu 1: `JP2`, `JP3`; okuyucu 2: `JP5`, `JP6`) 1-2
  arasındaki ince bağlantıyı maket bıçağıyla kesip 2-3'ü lehimleyin. 12/24 V ile beslenen okuyucu için V+ köprüsü
  (`JP1` / `JP4`) aynı şekilde 2-3'e alınır (V+ = giriş gerilimi).
- **Okuyucu, Wiegand:** D0/D1 doğrudan. Kart 4,7 kΩ ile 5 V'a çeker, 3,3 V'a kırpar.

### Güvenlik

- **Acil durum / yangın serbest bırakma bu karttan geçmez.** Turnikenin kendi yangın girişine bağlı kalmalı
  (Yangın Yönetmeliği md. 47). Bu kart kapalı ya da bozuk olsa da acil çıkışı etkileyemez.
- Röle sürücü kapılarında 10 kΩ aşağı çekme var: açılışta, DevKit çıkarılmışken ve firmware çökünce röle bırakılır.
- Röleler 10 A/250 VAC etiketli olsa da kart **yalnız düşük gerilim** (≤ 30 V) için yerleştirildi; 220 V bağlamayın.

## Doğrulananlar / doğrulanmayanlar

Doğrulanan (KiCad 9.0.9 komut satırı):
- Şematik ERC: **0 ihlal** (tüm önem seviyeleri).
- Şematikten çıkan netlist `scripts/design.py` ile **birebir** (`scripts/check_netlist.py`).
- PCB DRC (JLCPCB'ye uygun kurallar: iz/boşluk ≥ 0,15 mm, via ≥ 0,5/0,3 mm): **0 hata, 0 bağlantısız,
  şematik–PCB eşleşmesi 0 fark.** Kalan 58 uyarı ipek baskı çakışması (yazıların pad'e/kenara değmesi);
  JLC ipek baskıyı pad üstünden kırpar.

Doğrulanmayan:
- **Hiçbir şey üretilmedi veya ölçülmedi.** Güç katlarının ısınması, modem darbelerinde 4 V rayının düşmesi,
  Wi-Fi anten performansı, RS-232 seviyeleri masada denenmeli.
- **DevKit soket aralığı:** 22,86 mm Espressif'in KiCad footprint'inden, 25,4 mm forum bildirimlerinden; elimizdeki
  DevKit ile kumpasla ölçülmeli (iki aralık da delikli olduğu için risk düşük). DevKit gövdesinin ve USB'nin tam
  ölçüsü yaklaşık çizildi.
- **DevKitC-1 pin sırası** Espressif kullanım kılavuzundaki J1/J3 tablolarına göre yazıldı; klonlarda sıra farklı
  olabilir, takmadan önce kartın üzerindeki yazılarla karşılaştırın.
- **LCSC parça numaraları** hafızadan; JLC siparişinde her satır stok/kılıf açısından kontrol edilmeli.
- Yönlendirme Freerouting ile otomatik: elektriksel olarak tam ama estetik değil. İki buck döngüsü seri üretimden
  önce elle iyileştirilmeli.
- Klemenslerin kablo giriş yönü KiCad footprint'inin varsayılanına göre kart dışına bakacak şekilde konuldu;
  3B görünümde kontrol edin.

## Dosyalar

```
gate-board.kicad_pro / .kicad_sch / .kicad_pcb   KiCad 9 projesi
lib/turnike_gate.kicad_sym                        DevKitC-1 sembolü
lib/turnike_gate.pretty/                          DevKitC-1 soket footprint'i (22,86 + 25,4 mm)
scripts/design.py        Devrenin tek doğruluk kaynağı (parçalar, netler, BOM alanları, takılmayanlar)
scripts/gen_sch.py       design.py → şematik
scripts/gen_pcb.py       design.py → PCB yerleşimi, DSN; Freerouting sonrası GND dökümleri, yazılar
scripts/gen_bom.py       BOM ve JLC CPL dosyaları (takılmayan parçalar JLC dosyalarına girmez)
scripts/check_netlist.py Şematik netlisti design.py ile karşılaştırır
scripts/build.sh         Hepsini sırayla çalıştırır, ERC/DRC yapar, fab/ klasörünü doldurur
fab/                     Gerber zip, BOM, JLC BOM/CPL, şematik PDF, katman PDF'leri, STEP (3B modelsiz)
img/                     Görseller
```

Yeniden üretim KiCad 9 ve [Freerouting 1.9.0](https://github.com/freerouting/freerouting/releases/tag/v1.9.0)
ister (`FREEROUTING_JAR` ortam değişkeni; KiCad 9 sembolleri başka yerdeyse `KICAD9_SYMBOL_DIR`). Otomatik
yönlendirme her çalıştırmada biraz farklı sonuç verebilir. Kartı KiCad'de açıp **elle** düzenleyebilirsiniz; o andan
sonra `build.sh` yerine `build.sh export` kullanın (yoksa üreteç dosyaları baştan yazar).

## JLCPCB siparişi

1. `fab/gate-board-gerber.zip` yükle. **4 katman**, 1,6 mm, HASL kurşunsuz, yeşil maske yeterli.
   Katman sırası: F.Cu → In1.Cu → In2.Cu → B.Cu.
2. Dizgi (SMT assembly) istenirse `fab/bom_jlcpcb.csv` ve `fab/cpl_jlcpcb.csv` (modem bloğu hariç).
   THT parçalar (klemens, röle, soketler, başlıklar) elle lehimlenebilir veya "THT assembly" seçilir.
3. JLC önizlemesinde **dönüş açılarını** kontrol et (özellikle SOT-23 ve TO-263); KiCad ile JLC'nin sıfır açı
   tanımları bazı kılıflarda farklı.
4. Ağ geçidi kartları için modem bloğunun parçaları `fab/bom.csv`'de "Hayır (ağ geçidi kiti)" satırlarında.

## Sonraki fikirler

- LM2596'lar yerine senkron buck (ör. TPS54331/LMR33630) ile daha küçük ve serin güç katı.
- RS-485 (bazı turnike denetleyicileri Modbus konuşuyor).
- DIN ray kutusuna uygun boyut (sahada hangi kutu kullanılacağı belli olunca).
