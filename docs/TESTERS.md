# Toolbox test build: notes for testers

Thanks for trying Toolbox. This is an early test build, so expect rough edges. Please tell the admin about anything odd.

## 1. Install (unzip and run)

1. Copy `Toolbox-<version>-win-x64.zip` to your PC, for example to `Documents\Toolbox`.
2. Right-click the zip, choose **Extract All…**, and open the extracted folder.
3. Double-click **Toolbox.exe**. You don't need admin rights or a .NET install.
   - If Windows SmartScreen says "Windows protected your PC", click **More info**, then **Run anyway**. The test build isn't signed yet.
4. To update later, delete the old folder and extract the new zip. Your settings are kept in `%LOCALAPPDATA%\EdgeToolbox`.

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
