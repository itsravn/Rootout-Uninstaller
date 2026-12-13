# Rootout Uninstaller

<p align="center">
  <img src="docs/images/hero.png" alt="Rootout Uninstaller" width="100%">
</p>

[Türkçe](#türkçe) · [English](#english)

Windows 10/11 için hafif, kurulum gerektirmeyen program kaldırma ve temizlik aracı.
A lightweight, portable uninstaller and cleanup tool for Windows 10/11.

**[⬇ En son sürümü indir / Download the latest release](https://github.com/itsravn/Rootout-Uninstaller/releases/latest)**

### Ekran görüntüleri / Screenshots

| | |
|:---:|:---:|
| <img src="docs/images/programs.png" alt="Programlar / Programs"> | <img src="docs/images/cleanup.png" alt="Temizlik / Cleanup"> |
| **Programlar:** toplu ve sessiz kaldırma<br>**Programs:** batch and silent uninstall | **Temizlik:** geçici dosyalar ve önbellekler<br>**Cleanup:** temp files and caches |
| <img src="docs/images/themes.png" alt="Koyu ve açık tema / Dark and light theme"> | <img src="docs/images/settings.png" alt="Ayarlar / Settings"> |
| **Koyu ve açık tema**<br>**Dark and light theme** | **Ayarlar:** tema, dil, yedekleme<br>**Settings:** theme, language, backup |

<details>
<summary>Açık tema / Light theme</summary>

<img src="docs/images/programs-light.png" alt="Açık tema / Light theme">
</details>

---

## Türkçe

### Özellikler
- **Programlar:** Yüklü uygulamaları listeler; arama, sıralama ve son kullanım bilgisi (`UserAssist`, erişilebilirse `BAM`) sunar.
- **Kaldırma ve kalıntı tarama:** Programın kendi kaldırıcısını çalıştırır, ardından `%APPDATA%`, `%LOCALAPPDATA%`, `LocalLow` ve `HKCU\Software` altındaki kalıntıları güvenli / şüpheli olarak ayırıp gösterir. Silinen her öğe önce yedeklenir.
- **Toplu ve sessiz kaldırma:** Birden çok program seçilip sırayla kaldırılır. Bilinen kaldırıcılar (`QuietUninstallString`, MSI, NSIS, Inno Setup) sessiz çalışır.
- **Zorla kaldırma:** Kaldırıcısı eksik ya da bozuk programların kaydı, kurulum klasörü, kısayolları ve kalıntıları onayla silinir.
- **Sahipsiz veriler:** Belgeler / Saved Games ve Steam, Epic, GOG kütüphanelerinde artık yüklü olmayan programlardan kalan klasörleri bulur.
- **Temizlik:** Geçici dosyalar, küçük resim önbelleği, tarayıcı önbellekleri, Windows hata raporları ve arşiv çıkarma kalıntıları.
- **Geri alma:** Yedeklenen dosya, klasör ve kayıt anahtarlarını üzerine yazmadan geri yükler.
- **Ayarlar:** Sistem / Koyu / Açık tema, Türkçe / English.

### Güvenlik
- Yönetici izni **istemez** (`asInvoker`). Yalnızca izin yüzünden atlanan öğeler için **"Yönetici izniyle sil"** düğmesine basarsanız UAC penceresi açılır; her öğe yükseltilmiş süreçte yeniden denetlenir.
- Yalnızca tanımlı kök klasörlerde silme yapar, sembolik bağlantılara ve junction'lara girmez, `Windows` klasörüne dokunmaz.
- Ağa bağlanmaz, telemetri göndermez.

### Kurulum
1. [Releases](https://github.com/itsravn/Rootout-Uninstaller/releases/latest) sayfasından `Rootout.exe` dosyasını (ya da zip'i) indirin.
2. Çift tıklayın, kurulum gerekmez.
3. Uygulama imzasız olduğu için Windows SmartScreen uyarı gösterebilir: **Daha fazla bilgi → Yine de çalıştır**.

İndirilen dosyayı doğrulamak için: `Get-FileHash .\Rootout.exe -Algorithm SHA256` çıktısını `SHA256SUMS.txt` ile karşılaştırın.

Ayarlar, günlükler ve yedekler `%LOCALAPPDATA%\Rootout` altında tutulur. Kaldırmak için EXE'yi ve bu klasörü silmeniz yeterli.

### Derleme
Gereksinimler: Windows 10 (1809+) / 11, [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build .\Rootout.csproj
dotnet test .\Core.Tests\Rootout.Core.Tests.csproj
.\publish.ps1   # dist\ altında tek dosya EXE + zip + SHA256
```

`v*` etiketi gönderildiğinde GitHub Actions aynı betikle derleyip sürümü Releases'e ekler.

### Bilinen sınırlar
- Store (UWP / MSIX) uygulamaları listelenmez.
- `HKLM\Software` kalıntıları taranmaz.
- Yalnızca `win-x64`; ARM64 sürümü yok.

---

## English

### Features
- **Programs:** Lists installed apps with search, sorting and last-used info (`UserAssist`, and `BAM` when readable).
- **Uninstall and leftover scan:** Runs the program's own uninstaller, then scans `%APPDATA%`, `%LOCALAPPDATA%`, `LocalLow` and `HKCU\Software` for leftovers, split into safe and suspicious. Every deleted item is backed up first.
- **Batch and silent uninstall:** Select several programs and remove them one after another. Known uninstallers (`QuietUninstallString`, MSI, NSIS, Inno Setup) run silently.
- **Forced uninstall:** For programs with a missing or broken uninstaller, removes the registry entry, install folder, shortcuts and leftovers after confirmation.
- **Orphaned data:** Finds folders in Documents / Saved Games and in Steam, Epic and GOG libraries that belong to programs no longer installed.
- **Cleanup:** Temp files, thumbnail cache, browser caches, Windows Error Reports and archive extraction leftovers.
- **Restore:** Restores backed-up files, folders and registry keys without overwriting anything.
- **Settings:** System / Dark / Light theme, Turkish / English.

### Safety
- Does **not** require administrator rights (`asInvoker`). UAC is shown only when you press **"Delete with admin rights"** for items skipped due to permissions; each item is re-checked in the elevated process.
- Deletes only inside defined root folders, never follows symbolic links or junctions, never touches the `Windows` folder.
- No network access, no telemetry.

### Install
1. Download `Rootout.exe` (or the zip) from [Releases](https://github.com/itsravn/Rootout-Uninstaller/releases/latest).
2. Double-click it, no installation needed.
3. The app is unsigned, so Windows SmartScreen may warn you: **More info → Run anyway**.

To verify the download, compare `Get-FileHash .\Rootout.exe -Algorithm SHA256` with `SHA256SUMS.txt`.

Settings, logs and backups live in `%LOCALAPPDATA%\Rootout`. To remove the app, delete the EXE and that folder.

### Build
Requirements: Windows 10 (1809+) / 11, [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build .\Rootout.csproj
dotnet test .\Core.Tests\Rootout.Core.Tests.csproj
.\publish.ps1   # single-file EXE + zip + SHA256 in dist\
```

Pushing a `v*` tag makes GitHub Actions build with the same script and attach the files to a release.

### Known limitations
- Store (UWP / MSIX) apps are not listed.
- `HKLM\Software` leftovers are not scanned.
- `win-x64` only; no ARM64 build.

## License
[MIT](LICENSE)
