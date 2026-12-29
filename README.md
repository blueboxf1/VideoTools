# VideoTools Studio

**VideoTools Studio**, Windows (x64) için geliştirilmiş; donanım hızlandırmalı, gömülü önizleme ekranlı, modern ve hepsi-bir-arada bir video düzenleme ve dönüştürme aracıdır.

> **Sürüm:** `v1.2.0`  
> **Platform:** Windows 10 / 11 (x64)

---

## Öne Çıkan Özellikler

### Önizleme ve Zaman Çizelgesi
- **Gömülü Donanım Hızlandırmalı Önizleme:** Doğrudan `libmpv-2.dll` (`D3D11VA`, `hwdec=auto-safe`) üzerinden akıcı oynatma, duraklatma, dosyayı kapatmadan başa saran durdurma (`Stop`), kare ileri/geri gezinme ve sürükle-bırak ile dosya açma.
- **Pro Zaman Çizelgesi (Timeline):** Yakınlaştırma (zoom), ses dalga formu görünümü, keyframe çentikleri, başlangıç/bitiş düzenlenebilir zaman kutuları, sürükleme anında canlı zaman etiketi, `Seçili Alanı Koru` / `Seçili Alanı Çıkar` (reklam/boşluk silme) modları ve satır içi oynat/böl/sil aksiyonları.
- **3 Modlu Hassas Video Kesimi:**
  - **Tam Kare (Varsayılan):** GPU/CPU hızlandırmalı kare hassasiyetinde kesim (2–3 sn başlangıç fazlalığı bırakmaz).
  - **Akıllı Hızlı (Bandicut modu):** Yalnızca ilk GOP yeniden kodlanır, kalanı kayıpsız kopyalanır; geçiş noktası doğrulanır ve uyumsuzlukta otomatik Tam Kare moduna geçer.
  - **Kayıpsız Kopya (`-c copy`):** Keyframe hizalı en hızlı stream copy kesim; keyframe dışı başlangıçlarda canlı uyarı gösterir.

### Dönüştürme ve Donanım Hızlandırma
- **Otomatik GPU Algılama:** Sistemdeki `NVIDIA NVENC`, `AMD AMF` ve `Intel QSV` kodlayıcılarını gerçek 1 karelik test ile otomatik algılar; destek yoksa CPU kodlayıcılarına geçer.
- **Geniş Kodlayıcı Desteği:** GPU kodlayıcıların yanı sıra `x264`, `x265 (8/10/12-bit)`, `SVT-AV1 (8/10-bit)`, `VP9`, `ProRes`, `DNxHR` ve `FFV1`.
- **Gelişmiş Dönüştürme Sekmeleri:**
  - **Özet:** `MP4`, `MKV`, `WebM`, `MOV` konteyner seçimi ve ortak metaveri koruma (`Passthru Metadata`).
  - **Boyutlar:** Görsel kırpma (Crop), 4 kenar dolgu (Borders), döndürme (Rotate), yatay çevirme (Flip), çözünürlük limiti, `Optimal Size` ve `Allow Upscaling` kontrolü.
  - **Video:** Sabit kalite (`RF`/`CQ`) veya ortalama bit hızı, çok geçişli kodlama, VFR zaman damgasını koruyan `Kaynakla aynı` (`passthrough`) / `CFR` / `VFR`, dinamik GOP (`keyint = 10 × fps`), sınırlı/tam renk aralığı, `Preset`/`Tune`/`Profile`/`Level` ve özel FFmpeg argümanları.
  - **Ses:** Çoklu ses parçası desteği; `AAC`, `Opus`, `FLAC (16/24-bit)`, `ALAC`, `PCM`, `AC3`, `E-AC3`, `DTS`, `TrueHD` ve `Passthru` modları; Mixdown, Samplerate, DRC, Gain ve otomatik dil/kodek seçim kuralları.
  - **Bölümler (Chapters):** Bölüm işaretçisi oluşturma, düzenleme ve içe/dışa aktarma.

### Birleştirme, Bölme ve Toplu İşlem Kuyruğu
- **Video Birleştirici:** Tam uyumlu dosyalarda `-f concat -c copy` ile kayıpsız birleştirme; farklı çözünürlük, döndürme, piksel biçimi/bit derinliği (8-bit/10-bit), FPS, konteyner veya ses akışlarında otomatik yeniden kodlama, renk aralığı/ses normalizasyonu ve GPU→CPU yedekleme ile güvenli birleştirme.
- **Otomatik Bölücü:** Süreye veya hedef dosya boyutuna göre otomatik bölme.
- **Çoklu Kaynak & Ön Ayar (Preset) Yönetimi:** Birden fazla dosya/klasör açma, üst `Başlık (Title)` menüsünden hızlı geçiş, varsayılan `[Özel] Default` (MKV • x265 `fast` • RF 22) ve dahili (`General`, `Hardware`, `Professional/Proxy`) ön ayarları arama, klonlama, varsayılan yapma ve JSON olarak içe/dışa aktarma.
- **Gelişmiş Kuyruk, İstatistikler ve Günlük:** Canlı FPS, yüzde, hız ve kalan süre takibi; iş bazlı `Özet`, `İstatistikler` ve `Etkinlik Günlüğü (Log)` sekmeleri; işlem bitince otomatik eylemler (`Bilgisayarı Kapat`, `Uyku`, `Hazırda Beklet`, `Kilitle`, `Oturumu Kapat`, `Uygulamayı Kapat`).

---

## Kısayollar

| Kısayol | İşlev |
| --- | --- |
| `Space` / `Ctrl + Space` | Oynat-Duraklat / Durdur ve başa sar |
| `←` / `→` | 1 kare geri / ileri |
| `Ctrl + ←` / `Ctrl + →` | Önceki / sonraki keyframe |
| `Shift + ←` / `Shift + →` | 1 saniye geri / ileri |
| `Alt + ←` / `Alt + →` | 5 saniye geri / ileri |
| `S` veya `I` | Segment başlangıcını ayarla |
| `E` veya `O` | Segment bitişini ayarla |
| `B` veya `Ctrl + B` | Segmenti mevcut konumda böl / yeni segment ekle |
| `Ctrl + N` | Mevcut konumda yeni segment ekle |
| `Ctrl + P` | Yalnızca seçili segmenti önizle |
| `↑` / `↓` | Önceki / sonraki segmenti seç |
| `Delete` | Seçili segmenti sil |
| `M` | Sesi kapat / aç |
| `Alt + A` | Mevcut başlığı kuyruğa ekle |
| `Ctrl + Alt + A` | Tüm başlıkları kuyruğa ekle |
| `Ctrl + Shift + A` | Seçilen başlıkları kuyruğa ekle |

---

## İndirme ve Kullanım (Taşınabilir Sürüm)

Kurulum gerektirmeyen hazır sürümü kullanmak için:

1. [Releases](https://github.com/blueboxf1/VideoTools/releases/latest) sayfasından **`VideoTools-Portable-win-x64.zip`** arşivini indirin.
2. Arşivi dilediğiniz bir klasöre çıkarın.
3. **`VideoTools.exe`** dosyasını çalıştırın.

> Taşınabilir paket kendi .NET çalışma zamanını ve `bin_tools` içindeki `ffmpeg.exe`, `ffprobe.exe`, `libmpv-2.dll` bileşenlerini içerir; ek kurulum gerektirmez.

---

## Kaynak Koddan Derleme

### Gereksinimler
- Windows 10 / 11 (x64)
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- `bin_tools/` klasöründe bulunması gereken x64 ikili dosyalar (boyut nedeniyle Git deposuna dahil edilmemiştir):
  - `bin_tools/ffmpeg.exe`
  - `bin_tools/ffprobe.exe`
  - `bin_tools/libmpv-2.dll`

### Derleme ve Çalıştırma
```powershell
git clone https://github.com/blueboxf1/VideoTools.git
cd VideoTools

# bin_tools klasörüne ffmpeg.exe, ffprobe.exe ve libmpv-2.dll dosyalarını yerleştirin
dotnet build -c Release
dotnet run
```

### Taşınabilir Paket Oluşturma
```powershell
# Self-contained taşınabilir sürüm + ZIP arşivi üretir
.\publish-portable.ps1 -Mode Portable -Zip

# Sistemde .NET 8 Desktop Runtime kuruluysa daha hafif sürüm üretir
.\publish-portable.ps1 -Mode Lite
```

---

## Teknoloji Yığını
- **Dil ve Çatı:** C#, WPF (`.NET 8.0-windows`, `win-x64`, MVVM)
- **Arayüz:** `WPF-UI` (Fluent Design, Studio Dark tema)
- **Önizleme Motoru:** `libmpv-2.dll` (Doğrudan P/Invoke + `HwndHost`, D3D11VA)
- **Medya İşleme Motoru:** `FFmpeg` ve `FFprobe`
