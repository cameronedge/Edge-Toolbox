# Toolbox test build: notes for testers

Thanks for trying Toolbox. This is an early test build, so expect rough edges. Please tell the admin about anything odd.

## 1. Install once, then updates arrive by themselves

1. Run **EdgeToolbox.App-beta-Setup.exe**. The admin sends it, or it's in `Z:\Shared\Edge\Engineering\Drafting and Engineering\Special Projects\Toolbox\Releases\beta`.
   - It installs just for you: no admin rights, no .NET install. Toolbox starts, and it's in the Start menu.
   - If Windows SmartScreen says "Windows protected your PC", click **More info**, then **Run anyway**. The test build isn't signed yet.
2. You never reinstall.
   - Toolbox checks for a new version when it starts and every few hours, and downloads it in the background.
   - When it's ready, the bottom bar says **Update x.y.z ready – restart to apply**. Click **Restart**, or just keep working: the update is applied the next time you close Toolbox.
   - Toolbox never updates while a tool is running.
   - After an update, a short **What's new** note shows once on the start page.
3. Settings > Updates and access > **Release channel**:
   - **beta** gets new versions first.
   - **stable** gets only finished releases. Switching to stable waits for the next stable version.
4. Away from the office (Z: not mapped), Toolbox works normally and checks again later.
5. Your settings stay in `%LOCALAPPDATA%\EdgeToolbox` and your key in Windows Credential Manager, so updates keep both.
6. If you had the old zip copy, delete that folder and install with Setup.exe once.

## 2. First-run setup (about 1 minute)

A short setup window opens on the first start. You can click **Skip setup** and do all of this later in Settings (the gear icon).

1. **Company shared folder.** Leave **Set it later** ticked. It isn't set up yet.
2. **Cut sheet library.** The company default (`Z:\...\Standard Cut Sheets\Claude Lib`) is filled in. Change it only if your Z: drive is mapped differently.
3. **Claude API key.**
   - Choose **My own key**, unless the admin gave you a company key.
   - Paste the key and click **Save key and test connection**. You should see "OK".
   - The key is stored in Windows Credential Manager and never shown again.
4. **Diagnostics.** A quick check of AutoCAD, folders, the key and disk space. A "FIX" line is information only and doesn't block you.

### Getting a personal API key

1. Go to **https://console.anthropic.com**, sign in or create an account, and add a payment method (Billing).
2. Open **API keys**, click **Create key**, and copy it. It starts with `sk-ant-`.
3. Paste it into the setup window, or into Settings > Claude API key > My own key, then Save.
4. Keep it private. Don't email it or paste it in chat. A normal day of testing costs well under the $20/month guide.

If a tool needs Claude and no key is set, it stops with a message and an **Open Settings to add a key** button.

## 3. What to try

1. Use **Browse…** in the top bar to pick a project folder (the one that contains `Drafting`). Use a copy of a finished job, not a live one.
2. On the **Engineering** tab, try:
   - **Finish & Hardware Package**: from the materials list to schedules and cut sheets.
   - **WO Package Builder**: builds the work order package.
   - Door Schedule, Shop Drawing Review and Drawing Hyperlinker, if they're active in your build. Placeholders say "coming soon".
3. Each tool shows what it found. Confirm the inputs, then click **Run**. Nothing is ever deleted: a replaced file is archived next to it.

Things worth reporting: wrong or missing inputs it picked, wording that breaks the house rules, slow steps, crashes, or anything confusing.

## 4. Sending the admin a support bundle

If something goes wrong:

1. Note what you clicked and roughly when.
2. Crash details are saved automatically to `%LOCALAPPDATA%\EdgeToolbox\logs\crash.log`.
3. Zip the `%LOCALAPPDATA%\EdgeToolbox\logs` folder and send it to the admin with a short description.
   - Admins can also use **Admin > Diagnostics > Export support bundle…**, which adds the settings (never the key) and the diagnostics.
4. The logs contain no API key and no drawing content.
