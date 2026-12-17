# Toolbox: Swarm Work Plan (draft 1)

One manager and four workers. Every worker change is checked by the manager before it merges.

## Roles

| Role | Owns | Never touches |
|---|---|---|
| **Manager** | Spec, interfaces between layers, reviews and merges into `dev`, regression runs, promotion to `beta`/`main`, status reports to the admin | Writes no feature code |
| **W1: Shell & UX** | `Toolbox.App`: ribbon/tabs, project picker, light/dark themes, tool page frame, file-drop prompts, review grid control, admin screens | Core logic, file writes |
| **W2: Core platform** | `Toolbox.Core`: folder standard, SafeFileWriter, settings, house rules + overrides, logs, key store, updater, diagnostics | UI, PDF/CAD |
| **W3: Documents engine** | `Toolbox.Documents`: PDF render/tiles/text/OCR, page extract/merge, Bluebeam markups, link annotations, Excel I/O, AutoCAD Core Console runner | Claude, UI |
| **W4: Claude & tools** | `Toolbox.Claude` + `Toolbox.Tools`: API client, prompts + JSON schemas, the five tool recipes, fixtures and evals | Low-level PDF/file code (asks W2/W3) |

Each worker works in its own git worktree on `feature/<lane>-<topic>` branches. Workers don't edit each other's projects. A change across layers is a manager-approved interface change first.

## Manager review checklist (every merge)

1. It builds, and all tests pass.
2. No write to a project path outside SafeFileWriter, and no delete call on project paths. Both are enforced by a test.
3. No pricing columns read. No document content in logs.
4. Claude steps return schema-validated JSON. Prompts are versioned.
5. UI follows the light and dark themes and works at 125%/150% scaling.
6. The regression fixtures still match their baselines, or the change is explained and the baseline updated.
7. The change matches the spec. If not, the spec is updated in the same change.

## Phases

### P0: Foundations and risk spikes
Prove the risky parts before building on them.

| Spike | Owner | Pass condition |
|---|---|---|
| Open, render and extract pages from the 170 MB WACC arch set quickly | W3 | Page list + text with positions in under 30 s; one page rendered at 10 800 px |
| Write clouds, callouts and leaders that show in **Bluebeam's Markups List** and stay editable | W3 | Admin opens it in Revu and confirms |
| Zoom-to-area links, inside one PDF and to another PDF, that work in **Bluebeam** | W3 | Admin clicks through in Revu |
| Run the Core Console from the app, set attributes, SAVEAS, attach XREFs | W3 | The WACC `_Assets` entries reproduced on a copy |
| Claude reads a WACC finish-schedule tile set into schema JSON | W4 | It matches the existing WACC entry DWGs |
| App shell with tabs, themes, project picker, folder standard check | W1 + W2 | Runs against the WACC folder copy |
| SafeFileWriter + run log | W2 | Tests for archive-on-replace, locked files, and no delete |

### P1: Finish & Hardware Package (5.1)
The end-to-end pipeline with its review grid, run on a WACC copy. Acceptance: output matches the existing WACC `_Assets` (Finishes/Hardware DWGs, schedules, cut sheets) within the agreed differences.

### P2: Door Schedule (5.2) + WO Package Builder (5.4)
Acceptance:
- Golden Hotel door schedule reproduced.
- WACC WO packages built for all Dwg Nos, every reference resolved or flagged.

### P3: Shop Drawing Review (5.3) + Drawing Hyperlinker (5.5)
Acceptance:
- The Golden Hotel review finds the known issues (R-01…R-36) with few false positives.
- WACC arch set hyperlinked, every link jumps to the right area in Bluebeam.

### P4: Admin toolbox + beta packaging
Admin tab, usage and cost, keys, rules editor, diagnostics, regression runner. Installer + update channels. **Beta 1** goes to the admin.

## Fixtures (test data)

- Fixtures are kept out of the repo, under `C:\dev\Toolbox-fixtures\`. They are never committed, because they include client drawings.
  - `WACC\`: a copy of Waldorf Astoria Cherry Creek. The narrative copy has pricing columns removed.
  - `GoldenHotel\`: the files the earlier sessions used, plus their outputs as baselines.
- Tools always run on copies, never on the live Egnyte project, until beta.

## How the swarm runs

- The manager is the main Claude Code session in `C:\dev\Toolbox`. Workers are subagents, each in its own git worktree.
- The manager hands out one task per worker from the phase list, reviews each result against the checklist, and merges.
- The admin gets a short status report at the end of each phase, and checks anything only a human can check, such as Bluebeam behavior.
