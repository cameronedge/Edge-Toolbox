# Model eval: can a cheaper model do this step?

Edge Kit sends each Claude step to a set model: Opus for the hard reading, Sonnet for the rest. The model eval
tries cheaper settings on the same drawings, scores each one against known-good answers, and tells you which
steps can switch to a cheaper model without getting worse. Switching is a small settings file. No new release is needed.

## What it does

For each step below it sends the same pictures and text the tool sends, once for today's setting and once for each
cheaper setting. It only uses the test copies in `C:\dev\Toolbox-fixtures`, never a real project. It writes nothing
into any project folder.

| Priority | Step | Today | Tried | Scored against |
|---|---|---|---|---|
| 1 | Finish schedule read, WACC | Opus low | Sonnet low, Sonnet medium | the tags the team scheduled, plus today's answer |
| 2 | Door schedule + hardware sets, Golden Hotel | Opus | Opus low, Sonnet medium | the known-good door schedule |
| 3 | Door handing, 16 Golden Hotel doors | Opus | Opus low, Sonnet | the known-good door schedule |
| 4 | Cut sheet search + AI GEN sheet, 3 WACC items | Sonnet | Haiku | the maker's web site and name |
| 5 | Shop drawing review, 3 Golden Hotel sheets | Opus high | Opus medium | today's findings |
| 6 | Sheet pairing, takeoff scope, house rules | Sonnet | Haiku | today's answer |

A cheaper setting **passes** when it is never worse than today's on the numbers that matter: counts, sizes,
set numbers, tags. On a list of 20 or more items it may miss 1.

## What it costs

The dry run below prints every call and its worst-case cost. Last check, 2026-12-18:

- 42 calls. Worst case $13.44, typical $10.08. Real runs usually cost 40-75% of the worst case.
- With an $8.00 cap, steps 1 to 4 and 6 should fit. The shop drawing review (about $3.80 worst case) likely won't. Run it on its own later.

The cap is hard. Before every call it checks the money already spent plus that call's worst case. If the total
would go over the cap, the call is not sent. A step is only started when its typical cost still fits. Answers are
saved under `out\cache`. If you run it again, they are reused and nothing is charged twice.

## How to run it Monday

Open PowerShell in the Toolbox folder.

1. Dry run. This is free and makes no API calls. It checks that every drawing loads and prints the plan:

   ```
   dotnet run --project tools\Toolbox.Eval -- --budget 8.00
   ```

2. Live run. It uses the API key stored by Edge Kit Settings in Windows Credential Manager. Before spending
   anything it asks `Spend up to $8.00? (y/N)`. Type `y` to start.

   ```
   dotnet run --project tools\Toolbox.Eval -- --live --budget 8.00
   ```

   Run only some steps: `--steps doors.read-handing,cutsheets` (any part of the step names in the plan).
   Run the shop drawing review on its own later: `--live --budget 4.00 --steps shopreview.review-sheet`.

Results go to `C:\dev\Toolbox-fixtures\_out\eval`:

- `results-<date>.md` and `.csv`: the scored table, one row per setting, with PASS or FAIL and the reason.
- `recommended-model-overrides.json`: the cheapest passing setting per step. Steps that stay as they are have no entry.
- `eval-<date>.log`: every call, its model and its cost.

## How to apply the results

1. Read the results table. Check that you agree with each PASS.
2. Copy `recommended-model-overrides.json` to `%LOCALAPPDATA%\EdgeToolbox\model-overrides.json` on each PC.
   To set it for everyone, put it in the Edge Kit program folder instead, next to the app. A file in a PC's own folder wins over the one next to the app.
3. Restart Edge Kit. The run log shows a "model override" line for each step that used a different model.

To undo it, delete the file. You can also edit one line by hand, for example:

```json
{ "doors.read-handing": { "model": "claude-sonnet-5-5", "effort": "default" } }
```

`model` is a Claude model id. You can use `tier` instead, with `deep`, `standard` or `cheap`. `effort` can be
`low`, `medium`, `high` or `default`. Edge Kit skips a line it can't read and uses today's setting for that step.
