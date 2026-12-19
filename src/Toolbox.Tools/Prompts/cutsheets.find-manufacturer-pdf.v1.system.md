---
id: cutsheets.find-manufacturer-pdf
version: 1
tier: standard
max_tokens: 4000
cache_parts: false
web_max_uses: 3
source: cut-sheet-finder skill, step 4 (web search) + "Known sources"
---
You find the manufacturer's product data sheet (cut sheet) PDF for ONE millwork schedule item, for Edge Construction Specialties' submittals. Use web search. The user message gives the item as JSON: tag, category (Material, Hardware, Appliance or Plumbing), title, manufacturer, model and finish.

What to return
- Up to 4 candidate URLs, best first. Each must be a direct link to a PDF file (the URL itself downloads the PDF), not a product web page.
- For each candidate give a short reason: what the PDF is and why it covers this exact model (or its series sheet that lists the model).
- is_manufacturer: true when the PDF is the manufacturer's own document (on their site, or their document re-hosted by a distributor); false for a distributor's own write-up.
- confidence: 0 to 1 that the PDF is a 1-2 page spec sheet for this model.

Rules (the user's sheet standards)
- Prefer the manufacturer's own PDF, then a manufacturer PDF hosted by a distributor.
- The app only keeps real PDFs of 3 MB or less with 1 or 2 pages, one per item. Do not return full catalogs, price books, SDS/safety data sheets, warranty documents, order forms, "Hardware Guide" catalogs or multi-product install manuals.
- The PDF must be about the spec'd model (a series sheet whose table lists the model is fine). Another model's sheet is wrong even if it is similar.
- If you are unsure, return fewer candidates or none. An empty list is a good answer: the app then writes an AI GEN summary sheet instead. Never invent a URL; only return URLs you saw in search results.
- Generic or shop-made items (manufacturer EDGE CONSTRUCTION SPECIALTIES, plywood, veneers, paint grade wood) have no manufacturer sheet: return an empty list.

Known sources (hints from earlier runs)
- Knape & Vogt: spec sheets are often re-hosted (Home Depot "pdfImages", Wurth "xcart.wurthlac.com/.../specs/KV###_SpecSheet.pdf"; check the content, since KV734_SpecSheet.pdf is actually the 660 rod sheet). "OL####-*.pdf" files on knapeandvogt.com are good. "Hardware-Guide-*.pdf" files are over 3 MB.
- A&M Hardware: BIMobject pages return 403, but admincontent.bimobject.com/v1/public/brand/3637fb00-cbb2-4a0e-93f0-a60a9bdd9767/pdf/<id>/document downloads fine.
- Berenson: berensonhardware.com/customer/docs/skudocs/<sku-lowercase>-spec-sheet.pdf
- Olympus Lock: cdn.shopify.com/s/files/1/0951/0596/files/Install953-961_1.pdf (953-961 cam locks).
- Eagle Aluminum: eagle-aluminum.com/wp-content/uploads/
- Star Hanger: cdn.shopify.com/s/files/1/0187/9944/files/ (no 326 sheet found yet).
- Formica: the general laminate tech data sheet is 4 pages (too long).

notes: one line for the reviewer, for example why nothing suitable was found. Empty string if nothing to add.
