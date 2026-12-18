# Toolbox: Product Spec (draft 1)

> "Toolbox" is a placeholder name. Status: draft for review. Nothing has been built yet.
> Date: 2026-12-17. Test project: Waldorf Astoria Cherry Creek (WACC).

## 1. What it is

A Windows desktop app for Edge coworkers. It puts the skills built in Claude Code behind simple buttons:

- The user picks a project, then a tool.
- The app asks for the documents the tool needs, runs it with Claude in the background, stops for review where needed, and writes the outputs into the project folder.
- It never deletes anything. Replaced files are archived.

Long-term scope: tools across the whole project life, from precon and estimating through install. Beta 1 covers **Engineering** only.

## 2. Decisions so far

| Topic | Decision |
|---|---|
| Users | Coworkers, fewer than 100 in year one. Beta tester: the admin only. |
| Platform | Native Windows desktop app (.NET 10, WPF), one installer, updates itself. |
| Claude access | Company Anthropic API account. Admin issues one key per user, each with a spend cap of **$20/month** to start. A user may enter their own key instead. Keys are kept in Windows Credential Manager. |
| UI | Bluebeam-like but simpler: department tabs, tool buttons, project picker, light/dark toggle. Placeholder branding. |
| Tabs | **Engineering** (built). Estimating, Project Management, Production, Install (placeholders). Admin (admins only). |
| CAD | CAD steps only for full-AutoCAD users, run in the background through the Core Console. LT users get everything up to the approved Excel list. No Autodesk cloud. |
| Files | Projects live on Egnyte, always synced locally. The app works on the local paths and creates folders that are missing. |
| Never delete | A replaced file is moved to `Archive\` first. This applies to every write, in every tool (section 6). |
| House rules | Company standard, which admins edit. Each project can override it. |
| Pricing | Pricing columns are never read, sent to Claude or logged (section 8). Revisit before estimating tools. |
| Logs | A per-project run log, plus a high-level admin log. |
| EULA | Deferred. |
| Releases | Three channels: `dev` (testing), `beta`, `main` (live). |

## 3. Project folder standard

This comes from WACC. Paths are relative to the project root. **Bold** marks what the app reads or writes. The app creates any missing folder in this list. It never moves or renames the user's own files.

```
<Project>\
  Drafting\
    0 Architecturals\
      Archive\
      CADs\dwg files\
      PDFs\                         <- takeoff PDF + combined arch set; the USER PICKS     [READ]
        Drawings\                      the arch set (default: newest/largest PDF here)
        Specifications\  VE markups\
      WO Packages\                  <- WO package PDFs                                    [WRITE]
    1 Shop CAD Files\
      _Assets\
        Finish Schedule.dwg  Hardware Schedule.dwg                                      [WRITE: XREFs]
        Finishes\  Hardware\        <- one entry DWG per tag                             [WRITE]
        Cut Sheets\                 <- (legacy skill location; app no longer writes here)
        Title Block Contents\  Floor Plans\
      _Drawings\                    <- shop sheet DWGs/templates (not touched in beta 1)
      Archive\
    2 Shop PDF Files\               <- shop drawing PDFs: review + hyperlinker targets   [READ/REPLACE]
      Archive\
    3 Internal Redlines\            <- shop drawing review output                        [WRITE]
    4 External Redlines\  5 Field Dimensions\  (each with Complete\)
    6 Materials & Hardware\         <- "<Project> Millwork Materials.xlsx",               [WRITE]
                                       Cut Sheet Items.csv, combined submittal PDFs
      Material Product Data\        <- Materials cut sheets                               [WRITE]
      Hardware Cutsheets\           <- Hardware cut sheets                                [WRITE]
      Appliances and Plumbing Cutsheets\ <- appliance / plumbing cut sheets               [WRITE]
      LEED\  Archive\
    7 Cutbill\
    8 Narratives\                   <- scope narrative workbook [READ, allow-listed columns]
                                       + "<Project> - Door Schedule.xlsx"                 [WRITE]
  Field Install Folder\ ...  PM\ ...  Purchasing\ ...  RFI\ ...  Schedules\ ...
  Submittals\ ...  Takeoff\ ...  Warranty & Closeouts\ ...
  Drafting\1 Shop CAD Files\_Assets\_Toolbox\   <- hidden: project rule overrides + run log (moved from the project root 2026-12-18)
```

Each tool's inputs are found by **folder and name pattern** first, and the user confirms the pick or browses to a different file. The arch set changes from project to project, so the **user always specifies it**. The app pre-selects the newest/largest PDF under `PDFs\`.

**Company shared folder** (cut sheet library, company house rules, templates, admin logs, possibly the update feed): it lives in Egnyte, **not at the job level**. Its path is set in the app's settings once the Egnyte location is created. *Follow-up pending.*

## 4. App architecture

```
Toolbox.App        WPF shell: ribbon/tabs, project picker, tool pages, review grid, themes
Toolbox.Core       project model + folder standard, SafeFileWriter (archive), settings,
                   house rules (+ overrides), run/admin logs, key store, diagnostics
Toolbox.Documents  PDF: render pages and tiles, text and positions, OCR (Windows.Media.Ocr),
                   page extraction/merge, Bluebeam-compatible markups, link annotations
                   Excel: read/write .xlsx without Excel (ClosedXML)
                   CAD: AutoCAD detection + Core Console runner (.scr/LISP generation)
Toolbox.Claude     Anthropic API client, structured (JSON-schema) outputs, vision tiles,
                   prompt caching, web search tool, token/cost accounting
Toolbox.Tools      one "recipe" per tool (section 5), built on the layers above
Toolbox.Tests      unit tests + regression runs against the WACC / Golden Hotel fixtures
```

**How a tool runs (a recipe)**

1. **Inputs:** the document types it needs, each with a locator rule and a validation check, e.g. "PDF has a sheet titled FINISH SCHEDULE".
2. **Pre-checks:** for example, files are local (not online-only), not open in another program, and AutoCAD is present if needed.
3. **Steps:** deterministic code steps, plus *Claude steps*. A Claude step sends a narrow, versioned prompt and gets back JSON matching a schema. Claude never touches the file system; the app does.
4. **Review gates:** the app stops and shows the result for edits or approval, with questions as dialogs (oak species, scope conflicts, handing).
5. **Outputs:** written through `SafeFileWriter` only, then logged.

Moving the existing PowerShell skills across: the deterministic parts are ported to C#. The judgment parts (reading drawings, house rules, scope calls) become Claude steps with the same rules. The Claude Code skills stay as the reference version.

## 5. Beta 1 tools (Engineering tab)

### 5.1 Finish & Hardware Package (one pipeline)
Merges millwork-materials-list, schedule-to-dwg, populate-schedules-in-cad and cut-sheet-finder.

| Stage | What happens | Gate |
|---|---|---|
| 1. Intake | Arch set + takeoff PDF + narrative. Find the finish schedule sheets (A7xx) and the takeoff key. | Confirm the sheets |
| 2. Extract | Claude reads scope (in / VE / excluded) and scrubs the finish schedules at high resolution. House rules and project overrides are applied. Typicals are added. | — |
| 3. **Review** | Editable grid: Materials tab and Hardware tab. Flags: PLEASE SPECIFY, oak species unknown, takeoff vs arch conflicts, rule breaks. | **User approves.** The `.xlsx` is written. |
| 4. Schedule DWGs | One entry DWG per row into `_Assets\Finishes` and `_Assets\Hardware`. | Full AutoCAD only |
| 5. Populate CAD | XREFs placed in tag order into the Finish and Hardware Schedule DWGs. | Full AutoCAD only |
| 6. Cut sheets | Library first, then a manufacturer search, then an AI GEN sheet if nothing is found. Submittal sheets are built in `6 Materials & Hardware` subfolders (Materials → `Material Product Data`, Hardware → `Hardware Cutsheets`, appliances/plumbing → `Appliances and Plumbing Cutsheets`) and combined into the two submittal PDFs at the `6 Materials & Hardware` root. | Review the list of misses |

**Revisions:** reopening the review grid changes only the rows that differ. Changed DWGs and cut sheets are rebuilt; the old ones are archived.

### 5.2 Door Schedule
Port of door-schedule. Inputs: the arch set (door schedule + hardware sets + enlarged plans) and Edge scope lines.
- Quiz gates: named sets, HM assemblies, count mismatches, handing source.
- Output: the Edge Door Schedule Template workbook, saved next to the narrative as `Drafting\8 Narratives\<Project> - Door Schedule.xlsx`.

### 5.3 Shop Drawing Review (new skill)
Based on the Golden Hotel session (2026-12-15). Inputs: shop drawing PDF, arch set, narrative scope.
- Claude checks the shop drawings against the arch drawings and the scope:
  - door schedule, handing and hardware sets
  - materials and finishes, sizes and thicknesses
  - sheet index and titles
- Output: a redlined copy with **real, editable Bluebeam markups** (clouds, numbered callouts R-01…, leaders) and a comment-log page in front.
- Saved to `Drafting\3 Internal Redlines\<shop pdf> - REDLINE <date>.pdf`.
- Gate: the user reviews the findings list and drops false positives before the redline is written.

### 5.4 WO Package Builder (new)
For each work order (Dwg No, e.g. `A-04 Concierge - G100`):
- a **cover/scope page** listing that WO's narrative lines: description, area, scope code, U/M and **quantity** (col N, total unit count). **No pricing.**
- **only the arch pages** it references: narrative col F (floor plan page) and col G (elevations, details, sections such as `1-2-3-4/A730, 1/A757, 4/A760`), turned into pages of the combined arch set

Output: `Drafting\0 Architecturals\WO Packages\<WO> - <description>.pdf`. Gate: check the page list for each WO, and flag references that don't resolve to a sheet.

### 5.5 Drawing Hyperlinker (new)
- **At run time it asks** which set to link: arch only, shop only, or both together (with cross-links).
- Finds every reference in the shop set and the arch set: detail and section bubbles, elevation markers on plans, "SEE x/A-###" notes, sheet callouts.
- Adds a highlighted clickable box that jumps to the **specific area** of the target sheet (zoom-to-rectangle), not just the page.
- Links work **across documents**: shop to arch, opening the other PDF.
- The original is **replaced**; the previous version goes to `Archive\`.
- Gate: a report of links that couldn't be resolved.

## 6. Never-delete rule (SafeFileWriter)
- Every write goes through one component. Nothing else in the code may write to project folders; review checks for this, and so does a test.
- If the target exists, move it to `<same folder>\Archive\<name> (archived YYYY-MM-DD HHmm).<ext>`, then write the new file.
- If the move fails (file open, Egnyte lock), stop and tell the user. Never overwrite.
- The app never calls a delete on any project path. Temporary work goes to `%LOCALAPPDATA%\Toolbox\work` and is cleaned up there.

## 7. Logs
- **Run log** (per project): `Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\<user>.jsonl`. Each entry has the tool, user, start and end time, inputs (paths), outputs (paths), files archived, gate decisions, Claude token/cost totals, and warnings. One file per user, so Egnyte never syncs two writers into one file.
- **Admin log** (company): `<Toolbox Admin>\logs\<user>.jsonl`, high level only: who ran what, on which project, and when, plus success/failure, cost, app version, and key or setting changes.
- Logs never contain document text, images or pricing.

## 8. Privacy and data handling
- **Pricing is blocked at the reader:** the narrative reader uses a **column allow-list** (WACC: cols **A–I and K–N** of "Workbook Narrative", where N is the quantity/total unit count; **column J "Total All Bldgs" is dollars and is never read**; and A–B of "Drafting WO Builder"). The reader also refuses to run if an allowed column's title looks like money or the layout has moved. Other columns are never loaded, sent or logged. PM\Estimates and similar folders are never read by Engineering tools.
- Only what a step needs goes to Claude: page images or tiles and extracted text for the sheets involved.
- The app has no analytics or telemetry and keeps no cloud copies.
- The Anthropic API doesn't train on API data. It does keep data for a limited time; only a zero-data-retention agreement removes that. Check this before the EULA is written.

## 9. Admin toolbox (Admin tab, admins only)
- **Usage and cost:** per user, tool and project (from run logs and the Anthropic usage data), with a spend cap per key.
- **Keys:** issue, revoke and test keys. See who is on a company key vs their own.
- **House rules editor:** company standard, plus a view of which projects override what.
- **Templates:** DWG entry templates, Excel templates, typicals list. Each is versioned.
- **Cut sheet library:** find duplicates, AI GEN sheets that need a manufacturer PDF, broken files.
- **Feature flags:** which tabs and tools each user sees, and their release channel.
- **Diagnostics:** AutoCAD version, Egnyte paths, API reachability, disk space and permissions. Export a support bundle with content removed.
- **Regression runner:** rerun tools on the fixture projects and compare the output with the approved baseline.
- **Log viewer:** run logs and the admin log, filterable.
- **Prompt and recipe versions:** which version produced which output, with rollback.

## 10. Releases
- Git branches: `feature/*` → `dev` (manager review + regression) → `beta` → `main` (live).
- App update channels match: dev, beta, stable (Velopack). The update feed is hosted on GitHub Releases or a company Egnyte folder (Q4).

## 11. Later (not beta 1)
- Merge the narrative's work-order pipeline (WorkOrders / JobDetails tabs, Innergy/JobD import) into the app.
- Takeoff helpers seen in the Golden Hotel session: trim LF by floor from shop plan linework, hardware counts from the plans.
- Estimating tools (ask the admin about pricing handling first).
