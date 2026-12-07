# Tethra

**[Türkçe](#türkçe) · [English](#english)**

Telefonunuzun ekranını bilgisayarınızda gösterir. Kablo veya Bluetooth ile. İnternet gerekmez.
Shows your phone's screen on your computer. With a cable or Bluetooth. No internet needed.

---

## Türkçe

### 1. Bilgisayara kurun (Windows 10 / 11)

1. Bu bağlantıya tıklayın: **[Tethra-Setup.exe’yi indir](https://github.com/KayseriKirali38/Tethra/releases/latest/download/Tethra-Setup.exe)**
2. İnen dosyayı açın.
3. Mavi bir pencere çıkarsa (“Windows bilgisayarınızı korudu”): **Ek bilgi**’ye, sonra **Yine de çalıştır**’a tıklayın.
4. Bitti. Masaüstünde **Tethra** simgesi var. Açmak için ona çift tıklayın.

### 2. Telefona kurun (Android 8 ve üstü)

1. Bu sayfayı **telefonda** açın ve bu bağlantıya dokunun: **[Tethra.apk’yı indir](https://github.com/KayseriKirali38/Tethra/releases/latest/download/Tethra.apk)**
2. İndirme bitince dosyaya dokunun.
3. “Bilinmeyen uygulamalar” uyarısı çıkarsa: **Ayarlar**’a dokunun, **Bu kaynağa izin ver**’i açın, geri dönün.
4. **Yükle**’ye dokunun. (“Güvenli olmayan uygulama” uyarısı çıkarsa: **Ayrıntılar → Yine de yükle**.)
5. Bitti. Telefonda **Tethra** simgesi var.

### 3. Telefonu bilgisayara bağlayın (bir kez)

**Kablo ile (en hızlısı):**
1. Telefonda: **Ayarlar → Telefon hakkında → Yazılım bilgileri**. **Yapım numarası**’na 7 kez dokunun.
2. **Ayarlar → Geliştirici seçenekleri**’ni açın, **USB hata ayıklama**’yı açın.
3. Telefonu USB kablosuyla bilgisayara takın. Telefonda soru çıkarsa **Her zaman izin ver**’i işaretleyip **İzin ver**’e dokunun.

**Bluetooth ile (kablosuz, daha yavaş):**
1. Bilgisayarda: **Ayarlar → Bluetooth ve cihazlar → Cihaz ekle → Bluetooth**. Telefonunuzu seçin ve iki ekranda da onaylayın.

### 4. Kullanın

1. Bilgisayarda **Tethra**’yı açın.
2. Telefonda **Tethra**’yı açın ve **Paylaşımı başlat**’a, sonra **Başlat**’a dokunun.
3. İlk seferde iki ekranda da aynı 6 haneli kod çıkar. Aynıysa bilgisayarda **İzin ver**’e tıklayın.
4. Durdurmak için telefonda **Paylaşımı durdur**’a dokunun.

Tam ekran: **F11** veya görüntüye çift tıklayın. Çıkmak için **Esc**.

---

## English

### 1. Install on the computer (Windows 10 / 11)

1. Click this link: **[Download Tethra-Setup.exe](https://github.com/KayseriKirali38/Tethra/releases/latest/download/Tethra-Setup.exe)**
2. Open the downloaded file.
3. If a blue window appears (“Windows protected your PC”): click **More info**, then **Run anyway**.
4. Done. There is a **Tethra** icon on the desktop. Double-click it to open.

### 2. Install on the phone (Android 8 or newer)

1. Open this page **on the phone** and tap this link: **[Download Tethra.apk](https://github.com/KayseriKirali38/Tethra/releases/latest/download/Tethra.apk)**
2. When the download finishes, tap the file.
3. If it warns about “unknown apps”: tap **Settings**, turn on **Allow from this source**, go back.
4. Tap **Install**. (If it says “Unsafe app blocked”: **More details → Install anyway**.)
5. Done. There is a **Tethra** icon on the phone.

### 3. Connect the phone to the computer (once)

**With a cable (fastest):**
1. On the phone: **Settings → About phone → Software information**. Tap **Build number** 7 times.
2. Open **Settings → Developer options** and turn on **USB debugging**.
3. Plug the phone into the computer with a USB cable. If the phone asks, tick **Always allow** and tap **Allow**.

**With Bluetooth (no cable, slower):**
1. On the computer: **Settings → Bluetooth & devices → Add device → Bluetooth**. Pick your phone and confirm on both screens.

### 4. Use it

1. Open **Tethra** on the computer.
2. Open **Tethra** on the phone, tap **Start sharing**, then **Start**.
3. The first time, both screens show the same 6-digit code. If it matches, click **Allow** on the computer.
4. To stop, tap **Stop sharing** on the phone.

Fullscreen: **F11** or double-click the picture. **Esc** to leave.

---

## For developers

- `windows/` – Windows receiver (C#, WinUI 3, Media Foundation, Direct3D 11)
- `android/` – Android sender (Kotlin, Compose, MediaProjection, MediaCodec)
- `docs/protocol.md` – the wire protocol; `docs/measurements.md` – latency numbers
- `.github/workflows/release.yml` – pushing a tag `v1.2.3` builds `Tethra-Setup.exe` and `Tethra.apk` into a Release

Video only: no audio, no remote control, no internet. Nothing leaves the cable or Bluetooth link.
iPhone support is not built yet.
