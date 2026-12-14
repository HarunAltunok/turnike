# Paketleme ve kurulum (Master 6.3, 14.3, 15.2)

Sahada Docker yok. Edge, Ubuntu'da **systemd servisi**, Windows'ta **Windows servisi** olarak çalışır. Paketler
kendi .NET çalışma zamanını taşır (self-contained); kurulacak makineye .NET kurmak gerekmez.

## Paket üretmek

```bash
deploy/publish.sh                       # linux-x64, linux-arm64, win-x64
deploy/publish.sh --rid linux-x64 --version 0.2.1
deploy/publish.sh --sign ~/.ssh/turnike_release   # arşivleri SSH anahtarıyla imzalar
```

Çıktı `dist/turnike-<sürüm>-<rid>/`:

| Dizin | İçerik |
|---|---|
| `edge/` | Turnike.Edge + panel (wwwroot) + `SHA256SUMS` |
| `cloud/` | Turnike.Cloud + `SHA256SUMS` |
| `tool/` | `turnike-tool` (sertifika, anahtar, parola özeti, yedek doğrulama/devralma) |
| `install/` | `install.sh` + systemd birimleri (Linux) veya `install.ps1` (Windows) ve örnek yapılandırmalar |
| `VERSION` | sürüm, commit, hedef, derleme zamanı |

`appsettings.Development.json` (geliştirme anahtarları, bootstrap parolası) pakete girmez. `/health/live`
sürümü `0.2.0+<commit>` biçiminde döndürür; sahada hangi sürümün çalıştığı buradan görülür.

İmza doğrulama (sahaya çıkmadan, internetsiz yapılabilir):

```bash
echo "release@eventtech $(cat turnike_release.pub)" > allowed_signers
ssh-keygen -Y verify -f allowed_signers -I release@eventtech -n turnike-release \
  -s turnike-0.2.0-linux-x64.tar.gz.sig < turnike-0.2.0-linux-x64.tar.gz
```

## Ubuntu (Edge kutusu veya bulut sunucusu)

```bash
tar xzf turnike-0.2.0-linux-x64.tar.gz && cd turnike-0.2.0-linux-x64
sudo install/install.sh edge --package ./edge --backup-dir /media/turnike-yedek
sudo nano /etc/turnike/edge.json        # ilk kurulumda örnekten oluşturulur, servis başlatılmaz
./tool/turnike-tool new-key              # DeviceKey, KioskKey, AdminKey için üç kez
echo 'parola' | ./tool/turnike-tool hash-password
sudo systemctl start turnike-edge
```

| Yol | Ne |
|---|---|
| `/opt/turnike/edge` | uygulama (root sahibi, servis yazamaz) |
| `/opt/turnike/edge.prev` | bir önceki sürüm (rollback için) |
| `/etc/turnike/edge.json` | yapılandırma (0640 root:turnike), `TURNIKE_CONFIG` ile verilir |
| `/etc/turnike/edge.env` | gizli ortam değişkenleri (ör. `Edge__Cloud__ClientCertificatePassword=...`) |
| `/etc/turnike/certs` | sertifikalar |
| `/var/lib/turnike-edge` | SQLite veritabanı (servis kullanıcısı `turnike`) |

Birim dosyası (`turnike-edge.service`):

- `Type=notify`: servis, liste ve durumlar belleğe yüklenip HTTP dinlemeye başlayınca "hazır" sayılır.
- `WatchdogSec=30`: karar kilidi 15 sn içinde yanıt vermezse bekçi sinyali kesilir, systemd süreci yeniden
  başlatır (kilitlenen Edge, Master 15.2). Kalıcı durum SQLite'ta olduğu için yeniden başlatma güvenlidir.
- `Restart=always`, `StartLimitIntervalSec=0`: sahada servis asla "vazgeçmez".
- Sertleştirme: `ProtectSystem=strict`, `StateDirectory=turnike-edge` (yalnız burası yazılabilir), `NoNewPrivileges`,
  `PrivateTmp`, `ProtectHome`. Yedek diski `--backup-dir` ile drop-in olarak yazılabilir yapılır.

Güncelleme aynı komutla yapılır: servis durur, veritabanı dosyaları (db, -wal, -shm) birlikte
`/var/lib/turnike-edge/pre-upgrade-<zaman>/` altına kopyalanır, eski uygulama `.prev` olur, yenisi başlar ve
`/health/live` beklenir. Geri dönüş: `sudo install/install.sh rollback edge`. Kaldırma (veri kalır):
`sudo install/install.sh uninstall edge`.

**Fuar sırasında güncelleme yapılmaz** (Master 14.3). Kurulum günü önce yedek kutuda denenir.

## Windows (fuar alanındaki mevcut bilgisayar)

Yönetici PowerShell:

```powershell
Expand-Archive turnike-0.2.0-win-x64.zip; cd turnike-0.2.0-win-x64\turnike-0.2.0-win-x64
.\install\install.ps1 -Role edge -Package .\edge
notepad C:\ProgramData\Turnike\edge\config.json
.\tool\turnike-tool.exe new-key
Start-Service TurnikeEdge
```

- Servis `NT SERVICE\TurnikeEdge` sanal hesabıyla çalışır (parola yok, yönetici değil).
- `C:\ProgramData\Turnike\edge` yalnız SYSTEM, Administrators ve servis hesabına açık; `config.json` servise
  salt okunur.
- Başlatma türü "Otomatik (Gecikmeli)". Çökmede 5 sn / 10 sn / 30 sn sonra yeniden başlatılır.
- Güvenlik duvarında 5080/TCP yalnız Özel ve Etki alanı ağlarına açılır (fuar LAN'ı "Ortak" seçiliyse
  turnikeler bağlanamaz: ağ profilini Özel yapın).
- Paket özetleri kurulumdan önce doğrulanır; tutmazsa kurulum durur.
- Güncelleme, geri dönüş, kaldırma: `-Action install|rollback|uninstall`.
- Günlükler: Olay Görüntüleyicisi > Windows Günlükleri > Uygulama.

Windows'ta bekçi (watchdog) yoktur; Windows hizmet yöneticisi yalnız çöken süreci yeniden başlatır, kilitleneni
fark etmez. Bu yüzden sahada tercih Ubuntu kutudur; Windows mevcut bilgisayar kullanılacaksa kabul edilen bir
sınırlamadır.

## Başlangıçta reddedilen yapılandırmalar

Edge, aşağıdakilerden biri varsa **başlamaz** (sessizce güvensiz çalışmaktansa):

- `DeviceKey`, `KioskKey`, `AdminKey` boş, örnekteki `DEGISTIRIN-...` değerinde veya 16 karakterden kısa
- `Users` içinde PBKDF2 olmayan (düz parola gibi) bir özet
- Veritabanı başka bir kutuya bağlı (kopyalanmış disk) → hazır değil, karar vermez (bkz. DEVRALMA)

Bulut, `Cloud:Database:RequireLeastPrivilege=true` iken uygulama rolü süper kullanıcı, BYPASSRLS veya tablo
sahibi ise başlamaz.

## Doğrulananlar ve doğrulanmayanlar

Doğrulandı (bu depoda, Ubuntu 24.04 konteyner): `systemd-analyze verify` birimleri, `shellcheck` betikleri,
PowerShell 7.7 ile `install.ps1` ayrıştırma ve paket özet doğrulama fonksiyonu (sağlam paket geçer, değişen dosya
reddedilir), paketlenmiş Edge'in `TURNIKE_CONFIG` ile kalkması, panelin ve `/health/live` sürümünün sunulması,
örnek anahtarla başlamayı reddetmesi.

Doğrulanmadı: gerçek systemd altında `install.sh` (konteynerde PID 1 systemd değil), gerçek Windows'ta servis
kurulumu ve sanal hesap izinleri, linux-arm64 paketinin gerçek ARM cihazda çalışması. Bunlar kurulum provasında
(Faz 0 saha denemesi) kontrol listesine alınmalı.
