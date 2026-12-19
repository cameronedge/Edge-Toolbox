# Releasing Toolbox (admin checklist)

Users install once with Setup.exe. Every later version reaches them by itself: no reinstalling, no zips to hand out.

## How updates reach users

- **Feed:** the company release folder, one subfolder per channel:
  `Z:\Shared\Edge\Engineering\Drafting and Engineering\Special Projects\Toolbox\Releases\beta\` and `...\stable\`.
  You can change the folder in Admin > Feature flags > Updates (saved to company settings). GitHub Releases is an admin-only alternative; it needs a token on every PC.
- **App:**
  - checks at start and every 4 hours, and downloads the new version (usually a small delta) in the background;
  - shows "Update x.y.z ready – restart to apply" with a **Restart** button in the status bar;
  - if the user ignores it, applies the update when they close Toolbox (or at the next start);
  - never applies an update while a tool is running;
  - shows "What's new" once after updating.
- **Offline or Z: not mapped:** nothing is shown. The app tries again after 30 minutes and never blocks startup.
- **Channels:** each user picks **beta** or **stable** in Settings. Moving from beta to stable waits for the next stable version, so nobody is downgraded.
- **Why a folder and not GitHub for users:** the repo is private, so a GitHub feed would need a GitHub token stored on every PC. The Z: folder needs nothing on the user's side. GitHub still holds the code and the version tags.

## Product name (display only)

The app shows itself as **Edge Kit** (window title, header, first-run wizard, What's new, Start menu shortcut and installer, via `Brand.Name` in `src\Toolbox.App\Brand.cs` and `--packTitle` in `release.ps1`). The icon is `src\Toolbox.App\Assets\Branding\EdgeKit.ico` (exe, windows, `vpk pack --icon`).

The name is display-only. These keep the old names so updates and settings keep working; don't rename them: the assembly `Toolbox.exe`, the Velopack packId `EdgeToolbox.App` (and so the install folder), `%LOCALAPPDATA%\EdgeToolbox`, the Credential Manager target, the project data folder `_Toolbox` and the `Toolbox Admin` company folder. PCs that installed before the rename may keep a Start menu shortcut named Toolbox until they reinstall.

## Versions

SemVer. A beta is `x.y.z-beta.n` (0.4.0-beta.1, 0.4.0-beta.2, …), built from `dev` (or `beta`). A stable is `x.y.z` (0.4.0), built from `main`. Bump the patch for fixes and the minor for new tools. `0.4.0` is newer than any `0.4.0-beta.n`.

## Checklist: beta

1. `git checkout dev`, then `git pull`. The tree must be clean.
2. Run:
   ```powershell
   .\build\release.ps1 -Version 0.4.0-beta.1 -Channel beta -Notes "- What changed, one line per item"
   ```
   The script:
   1. refuses a dirty tree, the wrong branch or an existing tag;
   2. builds and runs all tests (`--blame-hang-timeout 3m`);
   3. publishes self-contained win-x64 and writes the notes as `WHATSNEW.md`;
   4. runs `vpk pack`, making a delta against the newest release in the feed;
   5. copies the release into `Releases\beta\`;
   6. creates the local tag `v0.4.0-beta.1`.
3. Push the tag: `git push origin v0.4.0-beta.1` (the script prints this command; it never pushes).
4. Testers get the update within 4 hours, or straight away if they restart Toolbox.

## Checklist: stable

1. Merge `dev` into `main` (via a PR), then `git checkout main` and `git pull`.
2. Run:
   ```powershell
   .\build\release.ps1 -Version 0.4.0 -Channel stable -NotesFile .\notes.md
   ```
3. Push the tag: `git push origin v0.4.0`.
4. Optional: add `-GitHubRelease` to also create a GitHub Release with the notes and Setup.exe. It needs `gh` and the pushed tag. Without the flag, nothing is uploaded.

## First install for a new user

Send them `Releases\<channel>\EdgeToolbox.App-<channel>-Setup.exe`, for example `EdgeToolbox.App-beta-Setup.exe`.
- It installs per user to `%LOCALAPPDATA%\EdgeToolbox.App`, with no admin rights, and adds a Start menu shortcut.
- To uninstall, use Windows Settings > Apps.
- User settings, logs and keys live separately (`%LOCALAPPDATA%\EdgeToolbox`, Credential Manager), so they survive reinstalls.

Fallback: `.\build\pack.ps1 -Version x.y.z` still makes a plain zip. A zip copy doesn't update itself.

## Rehearse without touching Z:

```powershell
.\build\release.ps1 -Version 0.4.0-beta.1 -Channel beta -Notes "test" -FeedRoot C:\temp\feed -Rehearsal -Configuration Debug
```
`-Rehearsal` skips the git checks and the tag. `-SkipTests` is allowed only together with it. To try it, extract `EdgeToolbox.App-beta-Portable.zip` from the test feed into a temp folder; it updates the same way and writes nothing to the registry or Start menu.

## If something goes wrong

- **A bad release:** release a fixed higher version. Apps never downgrade, so don't delete a release to roll back.
- **A user stuck on an old version:** check that Z: is mapped and their channel is right (Settings), then use Check for updates in Settings.
- **A user on a zip copy:** they install once with Setup.exe and are on the update path from then on.
