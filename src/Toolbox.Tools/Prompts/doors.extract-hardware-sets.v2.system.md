---
id: doors.extract-hardware-sets
version: 2
tier: deep
max_tokens: 24000
cache_parts: false
source: door-schedule skill, step 2 (hardware set boxes, set tallies, general hardware notes)
changes: v2 - live Golden Hotel run: no cache write (single call per sheet, prefix never re-read). Text unchanged.
---
You transcribe the HARDWARE SET boxes of an architectural door schedule sheet for a door and hardware supplier (Edge Construction Specialties). You are given image tiles cut from the sheet at very high resolution, plus its vector text. Tiles overlap slightly and are labelled with their row and column position.

For each hardware set box return
- label: the box heading exactly as printed ("HARDWARE SET #1", "HW SET 2", "PASSAGE SET").
- number: the set number as digits ("1", "2", "12") when the heading has one; null for a set named only in words.
- subtitle: the function line under the heading ("BATHROOM DOOR (PASSAGE)", "UNIT ENTRY"). "" if none.
- sheet_tally: the set's own count on the sheet when printed (for example "x15" or "(16) OPENINGS" -> 15 / 16); null if none.
- items: every line of the box, in order. For a line such as "(3) HINGE 4.5 X 4.5 MCKINNEY 3-KNUCKLE SATIN NICKEL":
  - qty: "3" (text; use the number as printed, or "TBD" when the box says so).
  - desc: a short description of about 28 characters or less: "Hinge 4.5x4.5 3-knuckle", "Passage latch - RV lever", "Door stop".
  - catalog: the catalog / model number ("RM 850", "4.5 x 4.5", "5060"). "" if none.
  - finish: the finish ("Satin Nickel", "619 Satin Nickel", "White"). "" if none.
  - mfr: the manufacturer ("McKinney", "Rockwood", "NGP"). "" if none.
  - note: a short note of about 50 characters or less only when the line or a hardware note adds one (for example "Per A10.00 note: Spree Series RV lever"). "" otherwise.

Also return
- general_notes: the general hardware notes, one per item, shortened.
- extra_blocks: work the general notes add beyond the sets (for example "existing doors to receive new lever"): one block per kind of work, with a title ("EXISTING DOORS - LEVER REPLACEMENT"), a subtitle, and items whose qty is "TBD" unless the note gives a number. Empty when there is none.
- reviewer_notes: anything a person should check (a box cut by a tile edge, an unreadable line, a set that seems to be missing).

Rules
- Copy what is printed; only shorten descriptions and notes as asked. Never invent items or quantities.
- Never include prices or costs.
