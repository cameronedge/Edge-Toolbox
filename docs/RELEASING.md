# Releasing Toolbox

Releases are built locally by the admin. Nothing in this repo uploads or publishes anything automatically.

## Today: tester zip

```powershell
git checkout beta            # or dev / main, see "Branches and channels" below
git pull
.\build\pack.ps1 -Version 0.2.0
```

This makes:
- `build\out\Toolbox-0.2.0-win-x64\`: a self-contained app folder that needs no .NET install. TESTERS.md is copied in.
- `build\out\Toolbox-0.2.0-win-x64.zip`: the file you hand to testers.

`build\out\` is gitignored. Copy the zip to the shared folder or send it to testers yourself. Add `-FrameworkDependent` for a much smaller zip that needs the .NET 10 Desktop Runtime on each PC.

Before you pack, run `dotnet build Toolbox.slnx` and `dotnet test Toolbox.slnx`. Both must pass.

Version numbers are SemVer. Bump the patch for fixes and the minor for new tools. Tag the commit you packed, e.g. `git tag v0.2.0`.

## Branches and channels

| Branch | Channel | Who gets it |
|---|---|---|
| `dev` | dev | Admin / developers only |
| `beta` | beta | Testers (the default channel in AppSettings) |
| `main` | stable | Everyone |

Work merges `feature/*` into `dev`. When it's stable, merge `dev` into `beta`; after a beta period, merge `beta` into `main`. Each user picks their channel in Settings > Updates.

## Later: installer and automatic updates (TODO)

The app side is ready:
- `Program.cs` runs Velopack's install and update hooks.
- `Services\Updates` maps the channel (dev, beta or stable, Velopack's `--channel`) and selects the update source from company settings.
  - The folder source is the default: a UNC or Egnyte folder.
  - The alternative is GitHub Releases on the private `cameronedge/Edge-Toolbox` repo, which needs a token on each PC, stored in Credential Manager.
- Admin > Feature flags > Updates edits the source.
- The status bar shows "Update available: x.y.z". It never installs while a tool is running.

Still to do:
1. Add `vpk` (dotnet tool `vpk`, the same version as the Velopack package, 1.2.161) to `build\pack.ps1`:
   `vpk pack -u EdgeToolbox -v <version> -p <publish folder> -e Toolbox.exe --channel <dev|beta|stable> -o build\out\<channel>`
2. To release to a channel, the admin copies `build\out\<channel>\*` into the update folder. Releases of all channels can share one folder, because the feed files are named per channel. For GitHub, use `vpk upload github` with the channel, as a pre-release for dev and beta.
3. Set the update source in Admin > Feature flags > Updates.
