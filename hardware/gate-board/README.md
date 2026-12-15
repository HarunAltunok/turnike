# Turnike kapı kartı (gate-board) — rev A

Bir turnikenin **iki yönünü** (giriş + çıkış) yöneten ESP32-S3 kartı. Okuyucudan gelen QR'ı alır, Edge'e
MQTT ile sorar (`turnike/v1/lanes/{hat}/...`, bkz. [docs/MQTT.md](../../docs/MQTT.md)), karara göre turnikenin
"aç" girişine kuru kontak verir ve geçiş sensöründen gelen teyidi `passage` olarak geri gönderir.

> **Durum:** Tasarım taslağı (rev A). Şematik ERC 0 ihlal, PCB DRC 0 hata; **hiç üretilmedi, hiç denenmedi.**
> Gerçek turnike ve okuyucu markası hâlâ belli değil (saha araştırması bekleniyor). Girişler bu yüzden esnek
> tutuldu; aşağıdaki varsayımlar sahada doğrulanmadan seri üretime geçilmemeli.

![PCB üst görünüm](img/pcb-top.png)

- Kart: **130 × 85 mm, 4 katman** (F.Cu sinyal · In1 GND düzlemi · In2 sinyal + GND dökümü · B.Cu sinyal), 4 × M3 delik.
- Bağlantılar kart kenarında: üstte iki okuyucu klemensi, RJ45 ve USB-C; altta güç, iki röle ve iki sensör
  klemensi; sağ kenarda ESP32 anteni (altında bakır yok).
- İz görünümü: [img/pcb-izler.png](img/pcb-izler.png) · şematik: [img/sematik.png](img/sematik.png),
  [fab/gate-board-sematik.pdf](fab/gate-board-sematik.pdf)

**Neden 4 katman:** 2 katmanda otomatik yönlendirme 9 bağlantıyı çözemedi. Kesintisiz GND düzlemi ayrıca
W5500'ün 100 Mbit hatları, USB ve ESP32 anteni için de doğru olanı. JLCPCB'de 4 katman 5 adet için birkaç dolar
fark ediyor.

## Kartta ne var

| Blok | İçerik | Neden |
|---|---|---|
| Güç | 12–24 V DC vida klemens, 1,5 A PTC sigorta, SS34 ters kutup diyodu, SMBJ28CA TVS, LM2596S-5.0 (5 V/3 A), AMS1117-3.3, USB-C (programlama + masada besleme) | Turnike panolarında 12 V ve 24 V ikisi de yaygın. LM2596 eski ama sağlam, 40 V'a kadar giriş, JLC'de bol stok. |
| MCU | ESP32-S3-WROOM-1-**N16R8** (16 MB flash, 8 MB PSRAM), RESET/BOOT tuşları, yeşil/kırmızı durum LED'i | Daha önce kararlaştırılan modül. Yerleşik USB sayesinde ayrı USB-seri çip yok. |
| Röle ×2 | SRD-05VDC-SL-C, AO3400A sürücü, flyback diyot, mavi LED, COM/NO/NC klemens | Turnike denetleyicilerinin "aç" girişi neredeyse her markada kuru kontak bekliyor. Röle kartı turnikeden tam yalıtır. |
| Sensör girişi ×2 | PC817C optokuplör, 5–24 V aktif sinyal **veya** kuru kontak (kart 5 V kaynağı verir) | Geçiş teyidi turnikenin kendi kartından gelir; farklı toprak olabileceği için yalıtımlı. |
| Okuyucu portu ×2 | Her port: V+ (5 V veya giriş gerilimi, 0,5 A PTC), GND, RX, TX, D0, D1. RX/TX lehim köprüsüyle **TTL** veya **RS-232** (MAX3232). D0/D1 **Wiegand** girişleri. | Okuyucu markası belli değil: GM67 gibi gömülü modüller TTL, sabit tezgâh okuyucular (Newland, Rakinda) çoğunlukla RS-232 veya USB, kart okuyucular Wiegand. |
| Ethernet (isteğe bağlı) | W5500 + HR911105A (manyetikli RJ45) | Fuar alanında Wi-Fi kalabalık; kablolu ağ tercih ediliyor. İstenmezse bu blok takılmadan sipariş edilir. Devre, sahada denenmiş açık kaynak [OpenJBOD rp2040](https://github.com/OpenJBOD/rp2040) kartının W5500 bölümünden alındı. |
| Genişleme | 8 pin başlık: 3V3, IO15, IO16, IO40, IO41, IO42, 5V, GND; 3 pin UART0 debug | İleride RS-485, I2C ekran, buzzer vb. için. |

### Neden kart başına 2 hat (4 değil)

1. **Bir turnike = iki yön.** Kural gereği çıkışta da QR okutuluyor (soft APB). Bir kart tam olarak bir turnikeyi
   yönetir: giriş okuyucusu + çıkış okuyucusu, giriş rölesi + çıkış rölesi, iki geçiş sensörü.
2. **UART sınırı.** ESP32-S3'te 3 donanım UART var; biri debug'a ayrıldı. 4 okuyucuyu UART ile bağlamak ek çip
   (çoklayıcı/SC16IS752) gerektirirdi.
3. **Arıza alanı küçük.** Bir kart bozulursa tek turnike durur, dört değil. Kart ~25–35 USD, yedeği ucuz.
4. **Kablo kısa.** Kart turnikenin içine/yanına konur; okuyucu ve röle kabloları 1–2 m'yi geçmez.

Dört yönlü (iki turnike) bir kart gerekirse rev B'de aynı blokları çoğaltıp SC16IS752 eklemek yeterli.

## Pin haritası (firmware için)

| GPIO | Görev | GPIO | Görev |
|---|---|---|---|
| IO4 | Röle 1 (giriş) — yüksek = çek | IO17 / IO18 | Okuyucu 1 RX / TX (UART1) |
| IO5 | Röle 2 (çıkış) | IO8 / IO9 | Okuyucu 2 RX / TX (UART2) |
| IO6 | Sensör 1 — aktif **düşük** | IO1 / IO2 | Okuyucu 1 Wiegand D0 / D1 |
| IO7 | Sensör 2 — aktif düşük | IO38 / IO39 | Okuyucu 2 Wiegand D0 / D1 |
| IO47 | Yeşil durum LED'i | IO10 / IO11 / IO12 / IO13 | W5500 CS / MOSI / SCLK / MISO |
| IO48 | Kırmızı hata LED'i | IO14 / IO21 | W5500 INT / RST (ikisi de aktif düşük) |
| IO0 | BOOT tuşu | IO19 / IO20 | USB D− / D+ |
| IO43 / IO44 | Debug UART0 TX / RX | IO15, IO16, IO40–42 | Genişleme başlığı |

IO3, IO45, IO46 (strapping) boş bırakıldı. IO35–37 N16R8'de PSRAM'a ayrılmış, kullanılmaz.
Röle sürücü kapılarında 10 kΩ aşağı çekme var: açılışta ve firmware çökünce röle **bırakılmış** kalır.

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
- Röleler 10 A/250 VAC etiketli olsa da kart **yalnız düşük gerilim** (≤ 30 V) için yerleştirildi;
  220 V bağlamayın (yalıtım mesafeleri buna göre değil).

## Doğrulananlar / doğrulanmayanlar

Doğrulanan (KiCad 9.0 komut satırı):
- Şematik ERC: **0 ihlal** (tüm önem seviyeleri).
- Şematikten çıkan netlist, `scripts/design.py` ile **birebir** (`scripts/check_netlist.py`).
- PCB DRC (JLCPCB'ye uygun kurallar: iz/boşluk ≥ 0,15 mm, via ≥ 0,5/0,3 mm): **0 hata, 0 bağlantısız,
  şematik–PCB eşleşmesi 0 fark.** Kalan 51 uyarı ipek baskı çakışması (yazıların pad'e/kenara değmesi) ve
  GND dökümünde 1 dar boyun; üretimi etkilemez, JLC ipek baskıyı pad üstünden kırpar.

Doğrulanmayan:
- **Hiçbir şey üretilmedi veya ölçülmedi.** Güç katının ısınması, LM2596 dalgalanması, Wi-Fi anten performansı,
  W5500 bağlantısı, RS-232 seviyeleri sahada/masada denenmeli.
- **HR911105A pin eşlemesi** KiCad kütüphanesindeki footprint'e ve OpenJBOD sembolüne dayanıyor; üretici
  föyüyle karşılaştırılmadı (Hanrun sitesine bu oturumdan erişilemedi).
- **LCSC parça numaraları** hafızadan yazıldı; JLC siparişinde her satır stok/kılıf açısından kontrol edilmeli.
  Numarası boş olan pasifler (R/C/LED) için JLC "basic part" eşleşmesi kullanılmalı.
- Otomatik yönlendirme (Freerouting) kullanıldı: elektriksel olarak tam ama estetik değil. LM2596 anahtarlama
  döngüsü ve USB hatları seri üretimden önce elle iyileştirilmeli.
- Klemenslerin kablo giriş yönü KiCad footprint'inin varsayılanına göre kart dışına bakacak şekilde konuldu;
  3B görünümde kontrol edin.

## Dosyalar

```
gate-board.kicad_pro / .kicad_sch / .kicad_pcb   KiCad 9 projesi
lib/turnike_gate.kicad_sym                        HR911105A sembolü
scripts/design.py        Devrenin tek doğruluk kaynağı (parçalar, netler, BOM alanları)
scripts/gen_sch.py       design.py → şematik
scripts/gen_pcb.py       design.py → PCB yerleşimi, DSN; Freerouting sonrası GND dökümleri, yazılar
scripts/gen_bom.py       BOM ve JLC CPL dosyaları
scripts/check_netlist.py Şematik netlisti design.py ile karşılaştırır
scripts/build.sh         Hepsini sırayla çalıştırır, ERC/DRC yapar, fab/ klasörünü doldurur
fab/                     Gerber zip, JLC BOM/CPL, şematik PDF, katman PDF'leri, STEP (3B modelsiz)
img/                     Görseller
```

Yeniden üretim KiCad 9 ve [Freerouting 1.9.0](https://github.com/freerouting/freerouting/releases/tag/v1.9.0)
ister (`FREEROUTING_JAR` ortam değişkeni). Otomatik yönlendirme her çalıştırmada biraz farklı sonuç verebilir.
Kartı KiCad'de açıp **elle** düzenleyebilirsiniz; o andan sonra `build.sh` yerine `build.sh export` kullanın
(yoksa üreteç dosyaları baştan yazar). Büyük devre değişikliğinde önce `design.py`'yi değiştirmek daha temiz.

## JLCPCB siparişi

1. `fab/gate-board-gerber.zip` yükle. **4 katman**, 1,6 mm, HASL kurşunsuz, yeşil maske yeterli.
   Katman sırası: F.Cu → In1.Cu → In2.Cu → B.Cu. Min. delik 0,2 mm (ESP32 altındaki termal vialar).
2. Dizgi (SMT assembly) istenirse `fab/bom_jlcpcb.csv` ve `fab/cpl_jlcpcb.csv`. THT parçalar (klemens, röle,
   RJ45, başlıklar) elle lehimlenebilir veya "THT assembly" seçilir.
3. JLC önizlemesinde **dönüş açılarını** kontrol et (özellikle SOT-23, SOT-223, LQFP-48, ESP32 modülü);
   KiCad ile JLC'nin sıfır açı tanımları bazı kılıflarda farklı.
4. Ethernet istenmezse U8, J11, Y1, FB1 ve "eth" bloğundaki pasifleri BOM'dan çıkar.

## Rev B fikirleri

- LM2596 yerine senkron buck (ör. TPS54331/LMR33630) ile daha küçük ve serin güç katı.
- RS-485 (bazı turnike denetleyicileri Modbus konuşuyor), PoE.
- DIN ray kutusuna uygun boyut (sahada hangi kutu kullanılacağı belli olunca).
- Saha araştırması sonrası kullanılmayan okuyucu arayüzünü kaldırmak (maliyet).
