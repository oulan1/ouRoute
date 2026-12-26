# GEMINI.md — ouRoute Technical Reference (by ouForge)

Dense navigation guide for future agent sessions. Current release: `v1.1.7`. Repo: `oulan1/ouRoute` (`main`).

## 1. Stack & Commands

- **Stack:** C# 12 / `.NET 8.0` (`net8.0-windows`), native WPF + WinForms (`NotifyIcon`/dialogs), `win-x64`, self-contained single-file (`EnableCompressionInSingleFile=true`, `DebugType=none`). No Electron/WebView2.
- **Version Source:** Single `Directory.Build.props` (`<Version>1.1.7</Version>`, `<Company>ouForge</Company>`). Installer reads version dynamically from assembly metadata.
- **Packages (`ouRoute.Shared`):** `BouncyCastle.Cryptography 2.5.1` (`Ed25519`), `System.Security.Cryptography.ProtectedData 8.0.0` (`DPAPI`).
- **Tests (`ouRoute.Tests`):** `xUnit 2.9.3`, `Microsoft.NET.Test.Sdk 17.12.0` (references only `ouRoute.Shared`).
- **Admin:** `tools/ouRoute.Admin` (local-only, gitignored), framework-dependent (`--self-contained false`).
- **Elevation:** `src/ouRoute.App/app.manifest` requires `requireAdministrator` (WinDivert driver).

```powershell
# Unit tests (19/19)
dotnet test tests/ouRoute.Tests/ouRoute.Tests.csproj -c Release

# Full local release build (tests -> Admin -> App -> payload.zip -> Desktop\ouRoute-Setup.exe + SHA-256 + secret audit)
.\release.ps1                    # build only
.\release.ps1 -Version 1.1.8 -Push # bump Directory.Build.props, build, commit, tag v1.1.8 & push

# Manual App publish
dotnet publish src/ouRoute.App/ouRoute.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish/app

# CLI flags:
# ouRoute.exe: --autostart | --perf-host | --perf-autostart | --from-perf | --cleanup-setup <path>
# ouRoute-Setup.exe: --uninstall | --silent-update | /SILENT | /VERYSILENT
# CI: pushing tag v* triggers .github/workflows/release.yml -> GH Release with ouRoute-Setup.exe + SHA256SUMS.txt
```

## 2. Directory & File Map

```text
Directory.Build.props                    # Single source of truth for Version & Company
release.ps1                              # Local build/test/SHA256/secret-audit/push release script
ouRoute.sln                              # Solution root
.github/workflows/release.yml            # CI: test -> publish App -> payload.zip -> publish Setup -> SHA256SUMS.txt -> GH Release
assets/                                  # ouRoute/ouSetup/ouCore/ouAdmin (.svg+.ico), mascot.png (36x45 pixel art)
core-assets/                             # Runtime core (ouCore.exe=winws2, ouTunnel.exe=xray, cygwin1.dll, WinDivert*, *.bin, lua/)
data/                                    # Public lists + strategies.json + encrypted Pro vaults (proxies.enc, pro_strategies.enc)
secrets/                                 # [GITIGNORED] ed25519_private.key, pro_master.key, *.plain.json, issued_keys.log
tools/ouRoute.Admin/                     # [GITIGNORED] Local owner WPF admin panel + StrategyGeneratorTester.cs
tests/ouRoute.Tests/CoreTests.cs         # xUnit: pricing, RID, Ed25519, 6-bit codec, AES-GCM/CTR, VLESS, naming, expiry, sanitizer/SHA256
src/ouRoute.Shared/
  Models/DomainModels.cs                 # Enums, DpiStrategy, ProxyServerEntry, SubscriptionState, DeepCheckResult, AppSettings, AnalyticsData
  Models/PricingCalculator.cs            # Tiered daily Pro price formula (6..180d + 365d=410 RUB)
  Crypto/OuRouteKeys.cs                  # Embedded Ed25519 PUBLIC key only (zero secrets)
  Crypto/RidGenerator.cs                 # HKLM MachineGuid (Registry64) -> SHA-256 -> XXXX-XXXX-XXXX
  Crypto/LicenseCodec.cs                 # OUR1-<b64url> offline Ed25519 key codec (flags: bit0 custom msg, bit1 utf8, bit2 expiresDay)
  Crypto/CompactTextCodec.cs             # 6-bit Cyrillic/symbol packer + UTF-8 fallback (<=200 chars)
  Crypto/VaultCrypto.cs                  # AES-256-GCM (key=SHA256(proMasterSecret)) for proxies.enc & pro_strategies.enc
  Crypto/Aes256CtrTransform.cs           # Stateful AES-256-CTR (128-bit BE counter) for TG MTProto obfuscated2
  Crypto/DpapiStore.cs                   # DPAPI CurrentUser encrypt/decrypt helpers
  Services/AppPaths.cs                   # All user data strictly in %AppData%\ouForge\ouRoute\data (+ cache/, runtime/)
  Services/VlessParser.cs                # vless:// URI parser -> Xray JSON config in memory
  Services/GeoIpLookupService.cs         # Country lookup (ip-api.com -> ipwho.is -> RU map)
  Services/ProxyNamingService.cs         # Auto-naming "<Страна> #<N>" with per-country renumbering
  Services/PacScriptGenerator.cs         # Generates /proxy.pac routing (DIRECT for local/RU banks, PROXY for target domains)
  Services/StrategySorter.cs             # Default vs best-first sort (errors asc, latency asc, unchecked last)
  Services/SupportReportSanitizer.cs     # Redacts vless/OUR1/RID/hex secrets + parses SHA256SUMS.txt
src/ouRoute.App/
  Program.cs                             # Entry: intercepts --perf-host / --perf-autostart BEFORE loading WPF/DirectX
  App.xaml[.cs]                          # Single-instance Mutex, IPC show event, EmergencyCleanup, HandoverToPerfHost (Environment.Exit)
  MainWindow.xaml[.cs]                   # Frameless MD3 UI (4 tabs: Home|TG Proxy|Services|Settings), tray icon+menu, updater, reports
  Controls/MascotOverlay.xaml[.cs]       # Pixel mascot: NearestNeighbor, drag/drop, moods, pillow sleep, Pro crown, remote, chat, NotifyMessage
  Styles/Md3Resources.xaml               # MD3 tokens fallback, pill buttons, switches, MdWavyProgressBar, cards
  Services/ThemeService.cs               # System/Dark/Light + 6 palettes, WCAG contrast, Win11 Mica + DWMWA_WINDOW_CORNER_PREFERENCE=33
  Services/SmoothScrollHelper.cs         # Attached CompositionTarget.Rendering pixel scroller (CanContentScroll=false on ItemsControl)
  Services/SettingsStore.cs              # JSON/DPAPI persistence + embedded fallback loader
  Services/AppLogger.cs                  # Ring-buffer diagnostics logger (toggleable)
  Services/AnalyticsService.cs           # Lightweight session timer + traffic counters (disabled in Perf Mode)
  Services/CoreEngineService.cs          # ouCore.exe lifecycle, Job Object, StopCompetingZapret, merged lists, retry (0xC0000142)
  Services/DeepCheckService.cs           # 12-target curl.exe HEAD check, PreviousDeepCheckErrors tracking, WinDivert batch reuse
  Services/DpiWatchdogService.cs         # Periodic DPI probe (2.5m, 3 fails -> switch to next best profile; off in Perf Mode)
  Services/GlobalHotkeyService.cs        # Win32 RegisterHotKey toggle (Ctrl+Alt+O / presets)
  Services/ConfigTransferService.cs      # Safe JSON export/import of portable settings + custom_*.txt (zero secrets)
  Services/VlessTunnelService.cs         # ouTunnel.exe (xray-core) local HTTP proxy via stdin JSON; ping & failover
  Services/PacServerService.cs           # 127.0.0.1:<port>/proxy.pac + HKCU Internet Settings + InternetSetOption/WM_SETTINGCHANGE
  Services/TaskSchedulerService.cs       # \ouForge\ouRoute ONLOGON HIGHEST task + DisableCompetingZapretAutostart
  Services/SubscriptionService.cs        # Ed25519 activation, deferred start, UTC HEAD check, in-memory vault decryption
  Services/GitHubSyncService.cs          # jsDelivr -> raw GitHub sync, releases/latest + ReleaseNotes + SHA256SUMS.txt verify
  Services/PerfConsoleHost.cs            # Headless Win32 AllocConsole host (purple ASCII, Q/Ctrl+C/X, SetProcessWorkingSetSize trim)
  Services/MascotKnowledgeBase.cs        # 13-topic offline Russian keyword/stem KB + related chips
  Services/TgWsProxy/                    # Native C# MTProto WS bridge (free): Constants, RawWebSocketClient, MsgSplitter, Pool, Service (DoH+CF+auto-port)
src/ouRoute.Installer/
  App.xaml[.cs]                          # Routes normal install / --uninstall / --silent-update
  InstallerWindow.xaml[.cs]              # Dark frameless rounded WPF installer/uninstaller (dynamic assembly version badge)
  SetupOperations.cs                     # Extracts payload.zip, shortcuts, HKCU Uninstall (dynamic DisplayVersion), self-delete, cleanup
```

## 3. Connections, Data Flow & External APIs

- **Local Persistence (`%AppData%\ouForge\ouRoute\data`):** `settings.json`, `analytics.json`, `subscription.dat` (DPAPI), `used_keys.dat` (DPAPI), `custom_*.txt` (never overwritten), `cache/*`, `runtime/*` (8.3 short paths).
- **DPI Engine (`core/ouCore.exe`):** Hidden process, Job Object (`KILL_ON_JOB_CLOSE`), stops competing `zapret`/`winws*` first. `DpiWatchdogService` switches profiles after 3 consecutive probe failures; `DeepCheckService` compares against `PreviousDeepCheckErrors` to detect TSPU changes and alert mascot.
- **Pro Proxy (`core/ouTunnel.exe` + `PacServerService`):** VLESS URI -> `stdin` JSON -> `127.0.0.1:<httpPort>` + `127.0.0.1:<pacPort>/proxy.pac` + `HKCU\...\Internet Settings` (restored on exit/reset).
- **TG WS Proxy (`Services/TgWsProxy/`):** Free, independent of DPI/VLESS. `127.0.0.1:<TgWsProxyPort>` (default `1443`), `FindFreeLoopbackPort` UI auto-offer on conflict, `obfuscated2` + `AES-256-CTR`, pooled TLS WS + fronting `sprinthost.ru` + CF WS fallback (DoH `1.1.1.1`/`dns.google` + Anycast in compat mode). Link: `tg://proxy?server=127.0.0.1&port={port}&secret=dd{secret}`.
- **Sync, Auto-Update & Integrity:** `cdn.jsdelivr.net/gh/oulan1/ouRoute@main/data/` -> `raw.githubusercontent.com` -> cache -> embedded. Updates via `api.github.com/repos/oulan1/ouRoute/releases/latest` with `ReleaseNotes`, `SHA256SUMS.txt` verification, throttled progress (60 ms), and `--silent-update`.
- **Tray & Hotkey:** Runtime-rendered `NotifyIcon` dot (gray off / green bypass / sky-blue TG Proxy / dual), dynamic menu (`Mode`, `Top-3`, `TG Proxy`), Win32 `RegisterHotKey` (`Ctrl+Alt+O` default).
- **Export/Import & Support Report:** `ConfigTransferService` saves/loads non-secret settings + `custom_*.txt`. Support report button copies sanitized diagnostics (via `SupportReportSanitizer`) without `RID`, keys, UUIDs, or TG secrets.
- **Pro Activation & Alerts:** Offline `Ed25519` verify, HTTPS `HEAD` `Date` check (`ya.ru` -> `cdn.jsdelivr.net` -> `github.com`), in-memory `AES-256-GCM` decryption. Mascot alerts (`NotifyMessage`) for new synced profiles/servers, TSPU regressions, and Pro expiry `<=48h` (once/day).
- **Performance Mode:** `MainWindow` sets `_isClosingConfirmed=true`, stops timers/watchdog/hotkey/mascot, calls `App.HandoverToPerfHost()` (`Environment.Exit(0)`). `PerfConsoleHost` runs pre-WPF and trims RAM via `SetProcessWorkingSetSize(-1,-1)`.

## 4. Key Customization Points

- **Version (`1.1.7`):** Single line in `Directory.Build.props` (run `.\release.ps1 -Version X.Y.Z` to bump + build + verify).
- **Branding / Links:** `Directory.Build.props` (`Company`), `ouRoute.App.csproj` (`Product`), `MainWindow.xaml` (titlebar), `GitHubSyncService.cs` (repo URLs), `MainWindow.xaml.cs` (`t.me/oulan1`, `releases/latest`).
- **Icons & Mascot:** `assets/*.{svg,ico}`, `assets/mascot.png` (`Assets/mascot.png`, `2x` `72x90` `NearestNeighbor`).
- **Themes & Window Corners:** `src/ouRoute.App/Styles/Md3Resources.xaml`, `src/ouRoute.App/Services/ThemeService.cs` (6 palettes, Mica, `DWMWA_WINDOW_CORNER_PREFERENCE`).
- **Mascot & KB:** `src/ouRoute.App/Controls/MascotOverlay.xaml[.cs]`, `src/ouRoute.App/Services/MascotKnowledgeBase.cs`.
- **Strategies, Lists & Keys:** `data/strategies.json`, `data/list-*.txt`, `data/proxy-domains.txt`, `data/*.enc` (re-encrypt via `ouRoute-Admin.exe`), `src/ouRoute.Shared/Crypto/OuRouteKeys.cs`.

## 5. Agent Ignore List (DO NOT read/index without direct request)

- **Secrets & Owner Tools (NEVER commit/print):** `secrets/`, `tools/`, `*Admin*`, `*.key`, `issued_keys.log`, `*.plain.json`.
- **Build & IDE Artifacts:** `bin/`, `obj/`, `publish/`, `artifacts/`, `payload.zip`, `.vs/`, `.vscode/`, `*.log`, `*.tmp`, `*.user`, `*.suo`.
- **Heavy Binaries & Assets:** `core-assets/*.exe` (`ouTunnel.exe` ~35 MB), `*.dll`, `*.sys`, `*.bin`, `assets/*.ico`, `assets/*.png`.
- **Large Data Files:** `data/ipset.txt` (~577 KB), `data/strategies.json` (~84 KB), `data/pro_strategies.enc` (~51 KB), `data/proxies.enc`.
- **Large Source Files (>300 L — search + targeted range only):** `MainWindow.xaml.cs`, `MascotOverlay.xaml.cs`, `MainWindow.xaml`, `TgWsProxyService.cs`, `Md3Resources.xaml`, `CoreEngineService.cs`, `PerfConsoleHost.cs`, `SetupOperations.cs`, `PacServerService.cs`, `MascotOverlay.xaml`, `RawWebSocketClient.cs`, `VlessTunnelService.cs`, `CoreTests.cs`, `VlessParser.cs`, `DeepCheckService.cs`.
