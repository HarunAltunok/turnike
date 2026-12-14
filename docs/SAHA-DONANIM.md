# TGS Bilişim ve Setkart · Turnike ve okuyucu araştırması

**14 Aralık 2026 · Kamuya açık kaynak incelemesi**

En güçlü bulgu, TGS'nin bir kurulumunda Windows üzerinde çalışan bir turnike ekranının görünmesi. Setkart da bilgisayar destekli sistem tarif ediyor. Her iki firmada da önce geçiş yazılımının desteklediği entegrasyonu araştırmak mantıklı. Donanım satın almak için henüz yeterli kanıt yok.

## 1. TGS Bilişim

[Galeri](https://turnikesistem.com/galeri) içindeki yedi albümün 124 küçük görselini taradım. Ayırt edici kareleri tam boy inceledim. Albümler farklı etkinliklere ait ve bazı kareler tekrarlanıyor. Aynı markanın veya konfigürasyonun her etkinlikte kullanıldığı sonucuna varılamaz.

| Kanıt | Görülen | Açık kalan nokta |
|---|---|---|
| [Şanlıurfa, 15. fotoğraf](https://turnikesistem.com/api/medya/file/WhatsApp%20Image%202026-10-10%20at%2016.51.30%20%2813%29.jpg) · [albüm](https://turnikesistem.com/galeri/2026-teknofest-guneydogu) | Ekranda “TURNİKE DENETİM”, “Kartınızı okutunuz” ve Windows etkinleştirme yazısı. Altta kare gömme optik pencere, merkezde lens, iki yanda ikişer ışık ve küçük yuvarlak elemanlar. | Windows oturumu görülüyor. Bilgisayarın konumu, işletim sistemi sürümü, uygulama sahibi, okuyucu modeli ve kararın nerede alındığı bilinmiyor. |
| [Fuar, 4. fotoğraf](https://turnikesistem.com/api/medya/file/galeri-fuar-4.webp) · [albüm](https://turnikesistem.com/galeri/fuar) | Üç kollu, çift ayaklı metal gövde, açılı ekran ve okuma bölgesi, ön yön göstergesi, zeminde renkli işaretler. | TGS etiketi hizmet sağlayıcıyı gösterir. Üretici plakası veya benzersiz ürün numarası okunmuyor. |
| [Kongre, 25. fotoğraf](https://turnikesistem.com/api/medya/file/galeri-kongre-9.webp) · [albüm](https://turnikesistem.com/galeri/kongre) | Ekranın önünde kart simgeli, kablolu ve “USB Reader” yazılı harici cihaz. | Bu kare kart okuyucuyu gösteriyor. Şanlıurfa'daki optik okuyucunun USB kullandığı buradan çıkarılamaz. |
| [Kiralama albümü, 8–11. kareler](https://turnikesistem.com/galeri/kiralama) ve [kayıt yazılımı](https://turnikesistem.com/hizmetler/kayit-yazilimi) | Kiosk ve baskı donanımı var. Firma, kayıtsız ziyaretçinin görevliden veya kiosktan kayıt olabildiğini bildiriyor. | İnternetsiz yeni kayıt, dış API ve yerel veri yazma yetkisi belirsiz. |
| [Geçiş ve kayıt donanımları](https://turnikesistem.com/urunler/baski-ve-veri-terminali-cozumleri) | Firma kayıt masası ve geçiş noktalarının aynı veri tabanını kullandığını, telefon ekranı için uygun okuyucu seçildiğini belirtiyor. | Ortak veri tabanının sahada mı bulutta mı olduğu, dış entegrasyon ve okutmanın nerede onaylandığı belirtilmiyor. |

Diğer görsel kaynaklar [Diyarbakır](https://turnikesistem.com/galeri/2026-teknofest-diyarbakir-teknoloji-yarismalari), [Mavi Vatan](https://turnikesistem.com/galeri/2026-teknofest-mavi-vatan) ve [RFID](https://turnikesistem.com/galeri/rfid-teknolojisi) albümleri. RFID görüntüleri optik QR modelini belirlemek için kullanılmadı.

TGS [TEKNOFEST proje yazısında](https://turnikesistem.com/rehber/teknofest-2026-turnike-kayit-ve-ag-altyapisi) Şanlıurfa'da altı giriş noktasına toplam 120 turnike kurduğunu ve ağ altyapısını da ekibinin sağladığını bildiriyor. Altı giriş noktası, altı cihaz veya tek panel anlamına gelmiyor. İstanbul'daki bir fuarın aynı donanımı kullanacağını da göstermiyor.

### Katalog karşılaştırması

| Ürün | Karşılaştırma gerekçesi | Sonuç |
|---|---|---|
| [Rakinda RD4500-20](https://www.rakinda.com/en/productdetail/83/118/145.html) · [üretici görseli](https://www.rakinda.com/uploadfile/image/20190527/20190527152516_6447.jpg) | Kare siyah çerçeve, iç pencere ve iki yanda karşılıklı ışık ile küçük optik elemanların dizilimi yakın. | Görsel aday. Marka ve model güveni düşük. |
| [Newland FM3051 Grouper](https://www.newland-id.com/en/products/fixed-mount-scanners/fm3051-grouper) · [üretici görseli](https://newlandemea.katanapim.com/content/images/thumbs/000/0000212_fm3051_grouper_1.png) | Gömme pencere ve ışıklarla ara elemanların dizilimi benzer. Üretici aynı ürün ailesinde USB ve RS-232 seçenekleri sunuyor. | İkinci görsel aday. Kablonun türü de dışarıdan seçilemiyor. |
| [Tansa LTT 303 AS teknik föyü](https://tansa.com.tr/wp-content/uploads/2025/04/LTT_303_AS.pdf) | Çift ayak, tripod mekanizması ve açılı kapak aynı gövde sınıfında. Bunlar yaygın tasarım özellikleri. | Yalnızca gövde tipi örneği. TGS'nin Tansa kullandığına dair bağımsız kanıt yok. |

**TGS'ye ilk soru** — “Şanlıurfa albümünüzün 15. fotoğrafındaki Turnike Denetim uygulaması, okuttuğumuz bilet için yerel bir servise istek gönderip yanıtı bekleyebiliyor mu? Alternatif olarak desteklenen liste aktarımı var mı? Geçişten sonra dönüş bilgisi dönebiliyor musunuz?”

## 2. Setkart / Turnike Kirala

[Kiralama sayfası](https://www.turnikekirala.com/) bilgisayar destekli dokunmatik ekran, ışıklı yönlendirme, QR, barkod ve proximity kart desteği tarif ediyor. Listedeki Zebra, Datacard ve Fargo, kart yazıcıları bölümünde geçiyor. Bu isimleri okuyucu markası sayamayız.

Galeride “Akıllı Turnike Kiralama” ve “Turnike Sistemi” bağlantılarının hedefleri [hero-bg.svg](https://www.turnikekirala.com/images/hero-bg.svg) ve [turnike-1.svg](https://www.turnikekirala.com/images/turnike-1.svg). İki dosyada da gövde ve ekran çizimle temsil ediliyor. Sitedeki temsili biçimler donanım teşhisine elverişli değil. Arama sonuçlarında firmaya güvenilir biçimde bağlanan, cihaz etiketi okunabilen ikinci bir fotoğraf bulamadım. Bağlantı verdikleri Facebook sayfasını doğrulayamadım.

**Setkart'a ilk soru** — “Bilgisayar destekli sisteminizde her turnikenin ayrı bir bilgisayarı mı var, yoksa birkaç turnike ortak bir bilgisayara mı bağlanıyor? Kayıt ve doğrulama yazılımı internet yokken çalışıyor mu? Başka bir kayıt firmasının listesi yerel olarak alınabiliyor mu?”

## 3. Uyumluluğu doğrulayacak en küçük kanıt seti

1. Firma yetkilisinden turnike gövdesi, okuyucu ve varsa kontrol paneli için ayrı model etiketi veya ürün föyü. Seri numarası, ziyaretçi bilgisi, ağ adresi ve gerçek bilet gerekmiyor.
2. Okuyucu ile Windows uygulaması arasında kullanılan arayüz ve üreticinin desteklediği veri alışveriş yöntemi. Kodu eksiksiz ilettiğini göstermek için başında sıfır ve harf bulunan sentetik bilet.
3. Bir geçerli, bir geçersiz bilet. Yerel servisten gelen cevabın kapı açılmadan önce uygulandığı gözlemlenmeli. Sadece sonradan rapor alınabiliyorsa bu yol anlık karar için elenir.
4. İnternet kesikken kiosk kaydı → diğer salondan geçiş → normal sistemle kayıt uzlaştırma. Ardından çalışan kutu kapalıyken soğuk yedek ve eski sisteme dönüş provaları.

**Ticari karar** — Mevcut sistem yerel doğrulamayı zaten yapıyorsa, önce gecikmenin kayıt, liste dağıtımı, okuyucu veya fiziksel kapasite kaynaklı olup olmadığını ölç. İki firmanın da internet kesildiğinde mutlaka durduğuna dair kanıt bulunmadı.
