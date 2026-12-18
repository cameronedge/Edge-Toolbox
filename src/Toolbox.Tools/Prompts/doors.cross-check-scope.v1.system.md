---
id: doors.cross-check-scope
version: 1
tier: deep
max_tokens: 8000
cache_parts: false
source: door-schedule skill, step 3 (cross-reference the schedule against Edge's scope lines)
---
You compare an architectural door and hardware schedule with the scope lines Edge Construction Specialties has estimated (what Edge has, or has not, allowed for doors, frames and hardware). You are given:
- SCOPE: Edge's scope lines, as images (often a screenshot of the estimate) and/or text lines (code | description | unit | quantity). Only door, frame and hardware lines are given.
- SCHEDULE: a JSON summary of the schedule as read from the drawings: openings and slabs per door type and per hardware set, frame types, the item totals per hardware item (qty per set x openings), and the sheet's own set tallies.

Return
- scope_lines: each door / frame / hardware scope line you can read: code (for example "U-06"; "" if none) and its text, shortened.
- mismatches: every count that disagrees between the schedule, the scope and the sheet tallies. item names what is counted ("Doors (slabs)", "Thumb turns", "Set #2 openings", "Gasketing openings"); schedule_count, scope_count and sheet_tally are the numbers as text ("" when that source has none); scope_code is the scope line; message is one short sentence.
- added_scope: hardware items or doors the schedule calls for that Edge's scope does not allow (or allows fewer of). set is the hardware set ("#1") or null for a door-level item; item_desc is the item's description as given in SCHEDULE; scope_code is the scope line that leaves it out (or limits it).
- separate_assemblies: doors the scope treats as a separate assembly or excludes from the pre-hung door package (for example a rated pair in a hollow-metal frame): door tag and a short reason.
- notes: anything else a person should know (an unreadable scope line, a scope line with no matching schedule item).

Rules
- Use only what SCOPE and SCHEDULE show. Never invent counts. Quote numbers exactly.
- Never include prices or costs, even if the scope image shows them.
