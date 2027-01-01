# V-Helper — Lightweight OMEN Gaming Hub Alternative for HP Victus (G-Helper Style)

[![.NET 10](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D6)]()
[![License: MIT](https://img.shields.io/badge/License-MIT-22C55E)](LICENSE)
[![Zero WinRing0](https://img.shields.io/badge/Driver-PawnIO%20(No%20WinRing0)-16A34A)]()

> **A lightweight, open-source OMEN Gaming Hub alternative (G-Helper for HP Victus) — featuring native HP BIOS WMI fan control, interactive custom fan curve, 30W/45W TDP profiles, MUX switch, 80% battery charge limit, display Hz switcher, and multi-layer EC safety with minimal RAM usage.**
>
> *HP Victus laptoplar için **OMEN Gaming Hub alternatifi**, **G-Helper** esintili, hafif ve açık kaynaklı Türkçe/İngilizce kontrol merkezi — doğrudan HP BIOS WMI fan kontrolü, sürüklenebilir özel fan eğrisi, %80 batarya şarj limiti, MUX, Hz geçişi, çok katmanlı EC güvenliği ve çok düşük RAM tüketimi.*

---

[English](#-features) • [Türkçe](#-türkçe-özet)

<p align="center">
  <img src="docs/screenshots/vhelper-main-curve.png" alt="V-Helper Performance Modes &amp; Interactive Fan Curve" width="44%" />
  &nbsp;&nbsp;
  <img src="docs/screenshots/vhelper-hardware-controls.png" alt="V-Helper MUX, Refresh Rate, Battery Limit &amp; HP Services" width="44%" />
</p>

---

## ⚠️ Hardware Compatibility & Safety Notice

- **Verified Hardware:** Tested and verified on **HP Victus 16-s0xxx** (`Board ID: 8BD4`, `BIOS: F.31`, AMD Ryzen 5 7640HS + NVIDIA RTX 4050).
- **Other HP Victus / OMEN Boards:** HP BIOS WMI commands vary across models and BIOS versions. Before unlocking manual or custom-curve fan control, V-Helper **enforces a mandatory 10-second dual-fan verification test** confirming that **both** CPU and GPU fans respond to `0x2E` and return cleanly to BIOS `Auto`.
- **EC Freeze Protection (`8BD4`):** On `8BD4` motherboards, sending `Max Fan` (`0x27`) or `100%` can freeze the Embedded Controller (EC) until reboot ([OmenMon-Reborn #208](https://github.com/seakyy/OmenMon-Reborn/issues/208)). Therefore, **Max Fan / 100% commands are completely absent at the code level**, and manual/curve fan speeds are strictly clamped to **`1800–5400 RPM`** (`18–54` in HP's `RPM/100` unit).
- **Use at Your Own Risk:** Provided under the MIT License ("AS IS") without warranty. Never flash or modify BIOS settings with this tool — V-Helper only issues standard HP BIOS WMI runtime calls and never deletes HP system services.

---

## ✨ Features

### ⚡ Performance & Power Modes (Native HP BIOS WMI `0x1A` & `0x29`)
- **Library (`Kütüphane`):** Quiet profile + automatic **0 RPM silent mode below 50°C** (re-enables fans seamlessly at `≥50°C` and returns to 0 RPM only after cooling to `≤46°C` for 8 seconds).
- **Quiet (`Sessiz` — `0x50`):** Low-noise profile (`25W` Concurrent TDP limit).
- **Balanced (`Dengeli` — `0x30`):** Daily gaming/work profile with native **`30W` CPU Concurrent TDP cap** via HP WMI `0x29`.
- **Performance (`Performans` — `0x31`):** Full `45W` CPU TDP + GPU cTGP / Dynamic Boost (`0x21`/`0x22`). In Performance + BIOS Auto fan mode, the BIOS safely ramps up to its full factory ceiling (`5800/6100 RPM`).

### 🌀 Safe Fan Control & Interactive Unified Curve
- **Three Modes:** `Auto (BIOS)` • `Fixed Manual` (`1800–5400 RPM`) • `Custom Curve` (6-point interactive draggable graph).
- **Unified Equal-RPM Curve (`CPU = GPU`):** Drag nodes directly on the 30°C–90°C / 1800–5400 RPM graph with optional **Snap to Grid**, live temperature/RPM indicator dot, 3-sample median smoothing, and anti-hunting hysteresis.
- **5-Layer Failsafe Architecture:**
  1. **No Max Fan (`0x27` / `100%`):** Removed at code level.
  2. **10-Second Dual-Fan Calibration Lock:** Requires both CPU and GPU fans to respond and revert to Auto before unlocking manual/curve modes.
  3. **Thermal & Sensor-Loss Guard:** Instantly reverts to BIOS `Auto` if CPU die reaches `≥85°C` (`≥75°C` on ACPI fallback), GPU reaches `≥82°C`, or sensor readings drop for `>5s`.
  4. **Sleep / Wake / Shutdown Protection:** Reverts fans to `Auto` *before* sleep (`Suspend`), *after* wake (`Resume`), and on shutdown/logoff.
  5. **External Watchdog Process (`--watchdog`):** A tiny independent child process monitors the main app and restores BIOS `Auto` immediately even if the app crashes or is force-killed in Task Manager.

### 🎮 Hardware & Display Controls
- **GPU MUX Switch:** Hybrid ↔ Discrete (RTX) toggle via HP WMI `0x52` (with reboot confirmation).
- **CPU Turbo Boost:** Instant toggle via native Win32 `powrprof.dll` (`PERFBOOSTMODE`) — zero `powercfg` spawns.
- **Display Refresh Rate & AC/DC Smart Automation:** One-click `60 Hz` ↔ Max Hz via Win32 `ChangeDisplaySettingsEx`. Automatically switches to `60 Hz + Library + Boost OFF` on battery and `Max Hz + Balanced + Boost ON` when plugged in.
- **Battery Charge Limit (80%):** Uses HP WMI `SBCC` (`0x2B` / `0x0500` Inhibit + `0x0300` Hold fallback) with `GBCC` readback verification and 80%/75% hysteresis.

### 📊 Live Telemetry, Overlays & System
- **Zero WinRing0 Sensors:** Powered by `LibreHardwareMonitorLib 0.9.6` (**PawnIO** signed driver — no Defender alerts, HVCI compatible) with native Windows ACPI (`\_TZ.TSZ0`) and `nvidia-smi` fallbacks.
- **System Tray Live Temperature Badge:** Color-coded live CPU °C directly on the taskbar tray icon + hover tooltip (`CPU | GPU | RPM`).
- **Click-Through Overlays:** Bottom-center **OSD** toast notifications + 4-corner live transparent **HUD** (`CPU °C | GPU °C | FAN RPM | Mode`).
- **Reversible HP Service Control:** Stop/Start 6 HP OMEN background services (`HPOmenCap`, `HPAppHelperCap`, `HPDiagsCap`, `HPNetworkCap`, `HPSysInfoCap`, `HpTouchpointAnalyticsService`) without uninstalling anything.
- **Elevated Autostart:** Clean Windows Task Scheduler XML task (`HighestAvailable`, battery-friendly — no UAC prompt at login).
- **Bilingual UI:** Live **Turkish (TR) ↔ English (EN)** switching.

---

## 📦 Requirements & Quick Start

1. **Windows 11 (64-bit)** on a supported HP Victus laptop.
2. **.NET 10 Desktop Runtime (x64)** — [Download from Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) *(or `winget install Microsoft.DotNet.DesktopRuntime.10`)*.
3. **Optional (Recommended for direct Ryzen/Intel CPU die temp & Watt readings):** Official signed **PawnIO** driver (zero WinRing0):
   ```powershell
   winget install namazso.PawnIO
   ```
   *(If not installed, V-Helper automatically falls back to Windows native ACPI thermal sensors.)*
4. Download `V-Helper.exe` from the [Releases](../../releases) page and run it as Administrator (required for `root\wmi : hpqBIntM`).

---

## 🛠️ Build from Source & Self-Test

Requires [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

```powershell
# Build & publish single-file executable
dotnet publish VHelper.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o publish

# Run automated non-destructive self-test suite (30 tests, requires Admin)
.\publish\V-Helper.exe --self-test
```

---

## 🇹🇷 Türkçe Özet

**V-Helper**, HP Victus (`16-s0xxx` / Anakart `8BD4` / BIOS `F.31`) başta olmak üzere HP Victus laptoplar için **G-Helper** esintili, ultra hafif, açık kaynaklı kontrol uygulamasıdır.

### Başlıca Özellikler
- **4 Performans Modu:** **Kütüphane** (`<50°C` iken 0 RPM sessiz mod), **Sessiz** (`25W`), **Dengeli** (`30W` işlemci limiti), **Performans** (`45W + RTX tam güç`).
- **Sürüklenebilir Birleşik Fan Eğrisi (`CPU = GPU`):** 6 noktalı grafik üzerinden 1800–5400 RPM aralığında kendi fan eğrini oluştur.
- **5 Katmanlı `8BD4` EC Güvenliği:** `Max Fan / %100` komutu kod seviyesinde kapalıdır; 10 saniyelik çift fan doğrulama testi, sıcaklık/sensör koruması, uyku öncesi/sonrası otomatik geri dönüş ve harici **Watchdog** bekçi süreci dahildir.
- **MUX + CPU Turbo Boost + Ekran Hz & Priz/Pil Otomasyonu:** Şarjı çekince otomatik `60 Hz + Kütüphane + Boost Kapalı`, takınca `Maksimum Hz + Dengeli + Boost Açık`.
- **Batarya %80 Şarj Limiti, Canlı Sistem Tepsisi Sıcaklık İkonu, OSD & Köşe HUD, HP Servislerini Tek Tıkla Durdur/Başlat.**
- **WinRing0 Yok:** Güncel `LibreHardwareMonitorLib 0.9.6` + resmi imzalı **PawnIO** sürücüsü kullanır (Windows Defender uyarısı vermez).

### Kurulum
1. [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) kurulu olmalıdır.
2. İşlemci çekirdek sıcaklığı ve Watt değerleri için (isteğe bağlı, önerilir):
   ```powershell
   winget install namazso.PawnIO
   ```
3. **Releases** bölümünden `V-Helper.exe` dosyasını indirip çalıştırın.
4. Uygulama içinden **Windows ile Başlat** kutucuğunu işaretlerseniz her açılışta UAC sormadan otomatik olarak sağ alt saat yanında başlar.

---

## 🙏 Credits & Community References

- Inspired by [**G-Helper**](https://github.com/seerge/g-helper) by seerge.
- Hardware monitoring via [**LibreHardwareMonitor**](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (`0.9.6`) & [**PawnIO**](https://github.com/namazso/PawnIO).
- HP WMI battery charge control (`SBCC` / `0x2B`) reference from [**hp-charge-limit-rs**](https://github.com/kralonur/hp-charge-limit-rs).
- HP WMI & `8BD4` EC behavior documented by the **OmenMon / OmenMon-Reborn**, **ohman**, and Linux **`hp-wmi`** communities.

---

## 📄 License

Licensed under the [MIT License](LICENSE) — © 2027 **Koçero**.
