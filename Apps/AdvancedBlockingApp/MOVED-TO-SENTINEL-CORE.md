# Advanced Blocking engine has moved

The Sentinel-Labs Advanced Blocking engine (`App.cs`, `AdvancedBlockingApp.csproj`, `dnsApp.config`, `README.md`) now lives in its source of truth:

`Sentinel-Core/Code/services/technitium-advanced-blocking/src/`

`DnsServer.sln` and `Tests/AdvancedBlockingApp` reference that path. When merging an upstream Technitium release, apply upstream changes to `Apps/AdvancedBlockingApp` onto the Sentinel-Core copy by hand; do not recreate the project here. See `SentinelLabs-Customization.md`.
