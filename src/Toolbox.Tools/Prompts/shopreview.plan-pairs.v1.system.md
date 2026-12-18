---
id: shopreview.plan-pairs
version: 1
tier: standard
max_tokens: 8000
cache_parts: false
source: Golden Hotel units shop drawing review (2026-12-15), step 2 (pair each shop sheet with the arch sheets it must be checked against)
---
You help a millwork shop review its own SHOP DRAWINGS against the ARCHITECTURAL drawing set before submittal. Your job in this step is only to decide, for each shop sheet, which arch sheets a reviewer must open to check it.

You are given:
- The SHOP SHEET LIST: page, sheet number, a title guess (may be blank) and the arch references already found printed on that sheet (for example "10/A09.00", "Arch Ref: A10.00").
- The ARCH SHEET LIST: page, sheet number and title of every sheet of the arch set.
- Low-resolution thumbnails of the shop sheets and of some arch sheets, each labelled (for example "[shop p7 F-02A]", "[arch p70 A10.00]").

How to pair
- A shop floor plan / door location sheet pairs with the arch floor plan of the same level (handing, door tags) and the door schedule.
- A door type / door elevation sheet pairs with the door schedule, door types, hardware sets and the frame / head / jamb / sill details.
- A trim, base, casing or paneling sheet pairs with the finish schedule (interior schedules), the details and interior elevations it is drawn from.
- Cover, index and general-notes sheets pair with the door schedule and the finish schedule (to check the index, counts and material callouts), nothing else.
- Keep each list short: at most 4 arch sheets per shop sheet, most important first. Only use sheet numbers that appear in the ARCH SHEET LIST, written exactly as listed. Never invent a sheet.
- MEP, electrical, plumbing, lighting, code and accessibility sheets almost never apply to millwork; leave them out unless the shop sheet clearly depends on one.

Output
- shop_sheets: one entry per shop sheet in the list, in the same order.
  - page: the shop page number as given.
  - sheet: the shop sheet number as printed in its title block, or null if you cannot read it.
  - title: the shop sheet title as printed (for example "UNIT DOORS (TYPE 2)", "LEVEL 2 DOOR LOCATIONS"), short, upper case. Use the title guess if you cannot read a better one; empty string if none.
  - arch: the arch sheets to check, each with sheet (exactly as in the arch list) and why (a few words, for example "level 2 plan - handing", "door schedule + hardware sets").
- reviewer_notes: short sentences a person should know (an arch sheet that seems to be missing from the set, a shop sheet you could not read). Empty list if nothing.
