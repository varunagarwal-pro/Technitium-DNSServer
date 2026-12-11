# 📋 Technitium-DnsServer — Status Tracker

![Project](https://img.shields.io/badge/project-Technitium--DnsServer-blue?style=flat-square)
![Status](https://img.shields.io/badge/status-in%20progress-yellow?style=flat-square)
![Version](https://img.shields.io/badge/version-15.6.2-blue?style=flat-square)

> [!NOTE]
> Canonical status ledger for Technitium-DnsServer and associated UI enhancements across Sentinel-Labs.

**Legend:** ✅ done | ⬜ pending | 📝 note

---

## 🔧 1. WebUI Multi-Tier Decoupling & Upstream Porting ![In Progress](https://img.shields.io/badge/-in%20progress-yellow?style=flat-square)

📝 Approved by user on 2026-11-18 (GO). Tasks below are locked.

- ✅ **Task 1.1: Extract Custom Sentinel UI to `sentinel-webui/`** (Receipt: `ev-20261118T175653Z-8bb8`)  
  Mirror all existing custom web assets (`index.html`, `main.css`, `dark-grey-mode.css`, `main.js`, `logs.js`, etc.) from `DnsServerCore/www/` into a standalone, dedicated `Technitium-DnsServer/sentinel-webui/` folder.
- ✅ **Task 1.2: Restore Pristine Stock Upstream UI in `DnsServerCore/www/`** (Receipt: `ev-20261118T175757Z-014c`)  
  Copy the pure upstream stock `www/` tree from `temp/DnsServer/DnsServerCore/www/` into `DnsServerCore/www/`, reverting all in-tree customizations so future upstream merges are 100% conflict-free.
- ✅ **Task 1.3: Verify C# Engine Compilation** (Receipt: `ev-20261118T175814Z-2f1f`)  
  Execute `dotnet build DnsServerApp/DnsServerApp.csproj -c Release` to verify that `DnsServerApp.dll` compiles cleanly with the restored stock `www/` directory.
- ✅ **Task 1.4: Document 3-Tier WebUI Switching Architecture** (Receipt: `ev-20261118T175942Z-3b0a`)  
  Update `SentinelLabs-Customization.md` to document the 3-tier WebUI model (Stock UI, Sentinel Glassmorphism UI, React SPA) and the `DNS_SERVER_WEB_SERVICE_WWW_FOLDER_PATH` environment variable in systemd drop-ins (`override.conf` / `console.conf`).
- ✅ **Task 1.5: Port Display Timezone to `technitium-webui` (Multi-Timezone with IST Default)** (Receipt: `ev-20261118T181537Z-4ed3`)  
  In `D:\Sentinel-Labs\technitium-webui`, implement persistent timezone selection supporting standard industry timezones (UTC, IST/Asia-Kolkata [default], US Eastern, US Central, US Pacific, London/GMT, Central European, Singapore, Tokyo, Sydney, and Browser Local) across all timestamp renderers (Query Logs, View Logs, Dashboard, Clients) on branch `feat/display-timezone`.
- ✅ **Task 1.6: Port Design System & Additive Themes to `technitium-webui`** (Receipt: `ev-20261118T184615Z-32eb`)  
  In `D:\Sentinel-Labs\technitium-webui`, preserve the default System, Light, and Dark themes and add our custom themes (Dark Grey / Charcoal, Amber, Glassmorphism) into a selectable dropdown and `src/theme/tokens.css` with 100% WCAG contrast on branch `feat/themes-custom-palettes`.
- ✅ **Task 1.7: Run Quality Verification Gates on `technitium-webui`** (Receipt: `ev-20261118T184639Z-cc80`)  
  Execute `npm run lint:colours`, `npm run lint:language`, `npm run typecheck`, and `npm test` across both feature branches, verifying zero regressions across all 2,651+ automated tests.
- ⬜ **Task 1.8: Prepare Upstream PR Submissions (Hold: Requires User Testing & Explicit Approval Gate)**  
  Prepare clean, descriptive PR branches and pull request bodies for upstream `byGarcia/technitium-console` submission only after comprehensive user testing and explicit written approval.

---

## 📅 Change Log

### 2026-11-18: Approved Plan & Adoption of `sentinel-webui`
![Status: In Progress](https://img.shields.io/badge/-in%20progress-yellow?style=flat-square)
- Plan approved by user. Folder naming established as `sentinel-webui`. Tasks locked for execution.

### 2026-11-19: Production Deployment to Mumbai Primary Node
![Status: Mumbai Deployed](https://img.shields.io/badge/mumbai-deployed-brightgreen?style=flat-square)
- Deployed full Technitium DNS Server Release binaries to `/opt/technitium/dns/` with pre-flight backup to `/opt/technitium/dns_backup_<timestamp>`.
- Deployed Tier 2 Sentinel UI to `/opt/technitium/sentinel-webui/`.
- Deployed Tier 3 Modern React Console to `/opt/technitium/technitium-console/`.
- Configured `/etc/systemd/system/dns.service.d/console.conf` activating Tier 3 (`technitium-console`) as the default active UI.
- Verified service `active (running)`, DNS resolution functional across local and external test queries, DoT (853) and web console (5380) healthy.
