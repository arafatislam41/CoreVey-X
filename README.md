<p align="center">
  <img src="assets/branding/CoreVeyX-Dark.svg" alt="CoreVey X" width="540" />
</p>

# CoreVey X

Windows hardware monitoring and diagnostics in English and বাংলা. The desktop app combines live sensor charts, drive health, history, and offline driver inventory in one place.

**[Download CoreVey X 1.5.1-beta for Windows 10/11 x64](https://github.com/arafatislam41/CoreVey-X/releases/tag/v1.5.1-beta)**

Choose the Setup installer or the Portable ZIP on the release page. This beta is unsigned and requires manual installation. Windows may display an unknown publisher warning. Keep Windows security protections enabled.

The public beta includes driver inventory. For offline driver matching, use an existing compatible index or import one in Driver Manager. No SDI database, torrent or driver packs are bundled.

**বাংলা** — [ডাউনলোড পাতায়](https://github.com/arafatislam41/CoreVey-X/releases/tag/v1.5.1-beta) Setup বা Portable ZIP বেছে নিন। এই বেটা সাইন করা নেই। অটো-আপডেট বন্ধ আছে।

## What you can inspect

- **Overview** displays processor, GPU, memory, temperature and power readings. Available sensors depend on the device and access mode.
- **Storage** shows SMART and NVMe information, drive history and warning details.
- **Driver Manager** separates offline inventory, online index checks, package download and installation approval. An index match alone cannot prove which driver Windows will activate.
- **Reports** exports diagnostic findings for review. Check exported reports for personal identifiers before sharing.

## Build from source

Use the .NET 10 SDK on Windows x64. Run the following from the repository root in PowerShell 7.

```powershell
dotnet restore CoreVeyX.sln
dotnet build CoreVeyX.sln -c Release --no-restore
dotnet build installer/CoreVeyX.Setup/CoreVeyX.Setup.csproj -c Release
```

The installer project builds the setup application. Signed releases require a reviewed payload, signing configuration and a separate release review.

## Verify changes

After restoring dependencies, run the reviewed test suites with temporary profiles and local package sources.

```powershell
./scripts/Test-Phase3Safety.ps1
```

These checks use synthetic devices and simulated transfers. Live device ranking, driver activation, recovery on physical hardware and release signing require separate verification.

## Data and updates

Installed profiles use `%LOCALAPPDATA%\CoreVeyX`. Portable builds keep profile data alongside the application under `data\`. Upgrade support recognizes earlier installations so existing settings, history and backups remain accessible. Keep a backup before trying a development build.

Monitoring works locally. Online update checks and driver downloads use separate network flows. Review the source, transfer mode and permissions before approving a download.

## Project links

[Contributing](CONTRIBUTING.md) · [Security policy](SECURITY.md) · [Code of conduct](CODE_OF_CONDUCT.md) · [License](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)

CoreVey X is developed by Md. Arafat Islam. The original source is MIT licensed. Bundled tools and dependencies retain their respective licenses.
