using System.Net;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Toolbox.Core;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.Core;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tests.CutSheets;

public sealed class CutSheetTests : IDisposable
{
    private readonly TempDir _dir = new("cs");
    private readonly PdfService _pdf = new();
    public void Dispose() => _dir.Dispose();

    private static string Text(PdfService pdf, string path, int page)
    {
        using var d = pdf.Open(path);
        return string.Join(" ", d.Words(page).Select(w => w.Text));
    }

    // ---------------- library CSV ----------------

    [Fact]
    public void LibraryCsv_RoundTrip_KeepsUnknownColumnsAndQuotes()
    {
        var csv = "﻿\"Key\",\"Type\",\"Manufacturer\",\"Model\",\"Owner\",\"Description\",\"Category\",\"File\",\"SourceUrl\",\"Pages\",\"Added\",\"Notes\",\"Price Note\"\r\n" +
                  "\"KV-8450FM\",\"MFR\",\"KNAPE & VOGT\",\"8450FM\",\"cam\",\"SLIDE, 100LB \"\"FULL\"\"\",\"Hardware\",\"PDFs\\Hardware\\KV-8450FM.pdf\",\"\",\"2\",\"2026-12-14\",\"line1\nline2\",\"x\"\r\n";
        var lib = CutSheetLibrary.Parse(_dir.Path, csv);
        var e = Assert.Single(lib.Entries);
        Assert.Equal("SLIDE, 100LB \"FULL\"", e.Description);
        Assert.Equal("line1\nline2", e.Notes);
        Assert.Equal("cam", e.Values["Owner"]);
        Assert.Equal(["Key", "Type", "Manufacturer", "Model", "Owner", "Description", "Category", "File", "SourceUrl", "Pages", "Added", "Notes", "Price Note"], lib.Columns);

        var again = CutSheetLibrary.Parse(_dir.Path, lib.ToCsv());
        Assert.Equal(lib.Columns, again.Columns);
        Assert.Equal(e.Values.OrderBy(k => k.Key), again.Entries[0].Values.OrderBy(k => k.Key));
    }

    [Fact]
    public async Task Library_SaveEntries_IsAdditive_RereadsCsv_AndArchivesOldIndex()
    {
        var root = CutSheetPdfs.Library(_dir.Combine("lib"), ("A-1", "MFR", "ACME", "100", "THING", "Hardware", @"PDFs\Hardware\A-1.pdf"));
        // someone adds a column + row in Excel after the run started
        File.AppendAllText(Path.Combine(root, "library.csv"), "\"B-2\",\"AI\",\"BETA\",\"200\",\"OTHER\",\"Materials\",\"AI\\B-2.json\",\"\",\"1\",\"2026-12-14\",\"\"\r\n");
        var writer = new SafeFileWriter();
        var add = new LibraryEntry { Key = "C-3", Type = "MFR", Manufacturer = "GAMMA", Model = "300", Category = "Hardware", File = @"PDFs\Hardware\C-3.pdf" };
        add.Values["Reviewer"] = "admin";
        var r = await CutSheetLibrary.SaveEntriesAsync(root, [add], writer);
        Assert.NotNull(r!.ArchivedTo);
        var lib = CutSheetLibrary.Load(root);
        Assert.Equal(["A-1", "B-2", "C-3"], lib.Entries.Select(x => x.Key));
        Assert.Contains("Reviewer", lib.Columns);
        Assert.Single(Directory.GetFiles(Path.Combine(root, "Archive"), "library (archived *).csv"));
    }

    // ---------------- search ----------------

    private CutSheetLibrary SearchLib() => CutSheetLibrary.Parse(_dir.Path,
        "Key,Type,Manufacturer,Model,Description,Category,File\r\n" +
        "AI-KV-8450FM,AI,KNAPE & VOGT,8450FM,FULL EXTENSION SLIDE,Hardware,AI\\AI-KV-8450FM.json\r\n" +
        "KV-8450FM,MFR,KNAPE & VOGT,8450FM,FULL EXTENSION SOFT-CLOSE DRAWER SLIDE 100LB,Hardware,PDFs\\Hardware\\KV-8450FM.pdf\r\n" +
        "KV-8400,MFR,KNAPE & VOGT,8400,FULL EXTENSION SLIDE,Hardware,PDFs\\Hardware\\KV-8400.pdf\r\n" +
        "OLY-CASCADE-953-961,MFR,OLYMPUS LOCK,953 / 954 / 955 / 960 / 961,CASCADE CAM LOCKS,Hardware,PDFs\\Hardware\\OLY.pdf\r\n" +
        "AI-BLACKENED-STEEL,AI,EDGE CONSTRUCTION SPECIALTIES,,BLACKENED STEEL SATIN,Materials,AI\\AI-BLACKENED-STEEL.json\r\n");

    [Fact]
    public void Search_PrefersMfrOverAi_AndRanksExactModelFirst()
    {
        var lib = SearchLib();
        var hits = lib.Search("KNAPE & VOGT", "8450FM", "DRAWER SLIDE");
        Assert.Equal("KV-8450FM", hits[0].Entry.Key);
        Assert.Equal("AI-KV-8450FM", hits[1].Entry.Key);
        Assert.Equal("KV-8450FM", lib.BestMatch("KV", "8450FMB")!.Entry.Key);           // finish suffix
        Assert.Equal("OLY-CASCADE-953-961", lib.BestMatch("OLYMPUS", "961")!.Entry.Key); // one of a series
        Assert.Equal("AI-BLACKENED-STEEL", lib.BestMatch("EDGE CONSTRUCTION SPECIALTIES", "", "BLACKENED STEEL, SATIN")!.Entry.Key);
        Assert.Null(lib.BestMatch("KNAPE & VOGT", "1234"));
        Assert.Null(lib.BestMatch("HAFELE", "262.50.359"));
    }

    // ---------------- downloader ----------------

    private (CutSheetDownloader D, FakeHttp H) Downloader(int maxTries = 2)
    {
        var h = new FakeHttp();
        return (new CutSheetDownloader(CutSheetDownloader.CreateHttpClient(h), _pdf, null) { MaxTries = maxTries }, h);
    }

    [Fact]
    public async Task Downloader_KeepsOnlySmallOneOrTwoPagePdfs_WithTheModel()
    {
        var (d, h) = Downloader(maxTries: 10);
        var ok = File.ReadAllBytes(CutSheetPdfs.Make(_dir.Combine("ok.pdf"), ["#20 8450FM SLIDE"], ["Install"]));
        var three = File.ReadAllBytes(CutSheetPdfs.Make(_dir.Combine("3.pdf"), ["8450FM"], ["b"], ["c"]));
        var other = File.ReadAllBytes(CutSheetPdfs.Make(_dir.Combine("o.pdf"), ["8400 SLIDE"]));
        var big = new byte[3 * 1024 * 1024 + 10]; "%PDF-1.4"u8.CopyTo(big);
        h.Routes["https://x.test/html"] = (HttpStatusCode.OK, "<html>nope</html>"u8.ToArray());
        h.Routes["https://x.test/big.pdf"] = (HttpStatusCode.OK, big);
        h.Routes["https://x.test/3.pdf"] = (HttpStatusCode.OK, three);
        h.Routes["https://x.test/other.pdf"] = (HttpStatusCode.OK, other);
        h.Routes["https://x.test/ok.pdf"] = (HttpStatusCode.OK, ok);
        var work = _dir.Combine("work");

        Assert.Equal("not a PDF", (await d.DownloadAsync("https://x.test/html", "8450FM", work)).Reason);
        Assert.StartsWith("too big", (await d.DownloadAsync("https://x.test/big.pdf", "8450FM", work)).Reason);
        Assert.Equal("3 pages (max 2)", (await d.DownloadAsync("https://x.test/3.pdf", "8450FM", work)).Reason);
        Assert.Equal("model not found on page 1", (await d.DownloadAsync("https://x.test/other.pdf", "8450FM", work)).Reason);
        Assert.Equal("HTTP 404", (await d.DownloadAsync("https://x.test/missing.pdf", "8450FM", work)).Reason);
        var good = await d.DownloadAsync("https://x.test/ok.pdf", "8450FM", work);
        Assert.True(good.Ok, good.Reason);
        Assert.Equal(2, good.Pages);
        Assert.True(File.Exists(good.TempPath));
        Assert.All(h.UserAgents, ua => Assert.Contains("Mozilla/5.0", ua));
    }

    [Fact]
    public async Task Downloader_TriesAtMostTwoUrlsPerItem()
    {
        var (d, h) = Downloader();
        h.Routes["https://x.test/c.pdf"] = (HttpStatusCode.OK, File.ReadAllBytes(CutSheetPdfs.Make(_dir.Combine("c.pdf"), ["ZCP-600"])));
        var (acc, attempts) = await d.TryCandidatesAsync(["https://x.test/a.pdf", "https://x.test/b.pdf", "https://x.test/c.pdf"], "ZCP-600", _dir.Combine("w"));
        Assert.Null(acc);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(2, h.Requested.Count);
    }

    // ---------------- sheets ----------------

    private static SheetHeader Header(string model = "8450FM") =>
        new("HW-04", "100LB Side-Mount Soft-Close Drawer Slide", "Knape & Vogt", model, "Anochrome", "Test Project", "Hardware");

    [Fact]
    public async Task ManufacturerSheet_HeaderOnEveryPage_LetterSize_VectorPages()
    {
        var src = CutSheetPdfs.Make(_dir.Combine("src.pdf"), ["#24 8450FM", "Full extension slide"], ["Installation 8450FM"]);
        var r = new CutSheetRenderer(_pdf, null);
        var outPdf = _dir.Combine("out.pdf");
        var info = await r.BuildManufacturerAsync(src, [1, 2], Header(), HighlightSpec.Parse(""), false, null, outPdf);
        Assert.Equal(2, info.Pages);
        Assert.True(info.AllVector);
        using var d = _pdf.Open(outPdf);
        Assert.Equal(2, d.PageCount);
        Assert.Equal((612.0, 792.0), d.PageSize(0));
        for (int p = 0; p < 2; p++)
        {
            var t = Text(_pdf, outPdf, p);
            Assert.Contains("HW-04", t);
            Assert.Contains("100LB SIDE-MOUNT SOFT-CLOSE DRAWER SLIDE", t);
            Assert.Contains("MFR: KNAPE & VOGT", t);
            Assert.Contains("MODEL: 8450FM", t);
            Assert.Contains("FINISH: ANOCHROME", t);
            Assert.Contains("TEST PROJECT", t);
            Assert.Contains($"Page {p + 1} of 2", t);
        }
        // the source page's own text survives as vector text, scaled under the header
        var words = d.Words(1);
        var inst = words.Single(w => w.Text == "Installation");
        Assert.True(inst.Box.Y > CutSheetRenderer.BodyTop);
        // only kept pages
        var one = _dir.Combine("one.pdf");
        await r.BuildManufacturerAsync(src, PageSpec.Parse("2", 2), Header(), HighlightSpec.Parse(""), false, null, one);
        using var d1 = _pdf.Open(one);
        Assert.Equal(1, d1.PageCount);
        Assert.Contains("Page 1 of 1", Text(_pdf, one, 0));
    }

    [Fact]
    public async Task Highlight_ExactlyOne_OnTheMostProminentPlace()
    {
        // model appears 3 times: small on page 1, big (title) on page 2, small again on page 2
        var src = CutSheetPdfs.Make(_dir.Combine("src.pdf"), ["intro 8450FM text"], ["#28 8450FM", "8450FM rated 100 lb"]);
        var r = new CutSheetRenderer(_pdf, null);
        var outPdf = _dir.Combine("hl.pdf");
        var info = await r.BuildManufacturerAsync(src, [1, 2], Header(), HighlightSpec.Parse(""), false, null, outPdf);
        Assert.Equal(1, info.Highlights);
        Assert.Equal(0, await YellowPixels(outPdf, 0));
        Assert.True(await YellowPixels(outPdf, 1) > 50);

        // one page, one product: no highlight unless asked for
        var single = CutSheetPdfs.Make(_dir.Combine("s.pdf"), ["#28 8450FM"]);
        Assert.Equal(0, (await r.BuildManufacturerAsync(single, [1], Header(), HighlightSpec.Parse(""), false, null, _dir.Combine("s1.pdf"))).Highlights);
        // series sheet (several models): highlighted even on one page
        Assert.Equal(1, (await r.BuildManufacturerAsync(single, [1], Header(), HighlightSpec.Parse(""), true, null, _dir.Combine("s2.pdf"))).Highlights);
        // explicit box, and "none"
        Assert.Equal(1, (await r.BuildManufacturerAsync(single, [1], Header(), HighlightSpec.Parse("p1:0.1,0.2,0.3,0.02"), false, null, _dir.Combine("s3.pdf"))).Highlights);
        Assert.Equal(0, (await r.BuildManufacturerAsync(src, [1, 2], Header(), HighlightSpec.Parse("none"), false, null, _dir.Combine("s4.pdf"))).Highlights);
    }

    private async Task<int> YellowPixels(string pdf, int page)
    {
        using var d = _pdf.Open(pdf);
        var png = await d.RenderPngAsync(page, 612);
        var dec = new PngBitmapDecoder(new MemoryStream(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var bmp = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Bgra32, null, 0);
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        var px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        int n = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            byte b = px[i], g = px[i + 1], rr = px[i + 2];
            if (rr > 230 && g > 220 && b < 200) n++;
        }
        return n;
    }

    [Fact]
    public void AiSheet_OneBadge_NoOtherAiMarkings_SourcesOnlyWhenGiven()
    {
        var r = new CutSheetRenderer(_pdf, null);
        var spec = AiSpec.Parse(FakeClaude.AiSpecJson);
        var outPdf = _dir.Combine("ai.pdf");
        r.BuildAi(spec, new SheetHeader("MTL-3", "Blackened Steel", "Edge Construction Specialties", "", "Satin", "Test", "Material"), null, new DateTime(2026, 12, 17), outPdf);
        var t = Text(_pdf, outPdf, 0);
        Assert.Contains("PRODUCT SPECIFICATION SUMMARY", t);
        Assert.Contains("SPECIFICATIONS", t);
        Assert.Contains("12/17/2026", t);
        Assert.Contains("(verify)", t);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(t, "AI GEN"));
        Assert.DoesNotContain("GENERATED SUMMARY", t);
        Assert.DoesNotContain("SOURCES", t);

        spec.Sources.Add("example.com - finish data");
        r.BuildAi(spec, new SheetHeader("MTL-3", "Blackened Steel", "", "", "", "Test", "Material"), null, DateTime.Today, _dir.Combine("ai2.pdf"));
        Assert.Contains("SOURCES", Text(_pdf, _dir.Combine("ai2.pdf"), 0));
    }

    // ---------------- full run ----------------

    private (CutSheetBuilder B, FakeClaude C, FakeHttp H, ToolRunContext Ctx, FakeHost Host, FakeRunScope Log, ProjectContext P, string Lib) Rig()
    {
        var lib = _dir.Combine("lib");
        Directory.CreateDirectory(lib);
        var proj = _dir.Combine("Proj");
        Directory.CreateDirectory(Path.Combine(proj, "Drafting"));
        var p = new ProjectContext(proj);
        var claude = new FakeClaude();
        var http = new FakeHttp();
        var host = new FakeHost();
        var log = new FakeRunScope();
        var b = new CutSheetBuilder(claude, _pdf, null, CutSheetDownloader.CreateHttpClient(http),
            new CutSheetBuilderOptions { LibraryRoot = () => lib, Clock = () => new DateTime(2026, 12, 17) });
        var ctx = new ToolRunContext
        {
            Project = p, Inputs = new Dictionary<string, string>(), Host = host, Log = log,
            Writer = new SafeFileWriter(), WorkFolder = _dir.Combine("work"),
        };
        return (b, claude, http, ctx, host, log, p, lib);
    }

    private static CutSheetItem Item(string tag, string cat, string title, string mfr, string model, string finish = "") =>
        new(tag, cat, title, mfr, model, finish, $"{tag} {title}");

    [Fact]
    public async Task Build_LibraryDownloadAiAndSkip_OutputPathsCombineOrderAndItemsCsv()
    {
        var (b, claude, http, ctx, host, log, p, lib) = Rig();
        CutSheetPdfs.Make(Path.Combine(lib, @"PDFs\Hardware\OLY.pdf"), ["#18 953 CAM LOCK", "954 955 961"]);
        CutSheetPdfs.Library(lib, ("OLY-CASCADE", "MFR", "OLYMPUS LOCK", "953 / 961", "CAM LOCKS", "Hardware", @"PDFs\Hardware\OLY.pdf"));
        http.Routes["https://mfr.test/8450fm.pdf"] = (HttpStatusCode.OK, File.ReadAllBytes(CutSheetPdfs.Make(_dir.Combine("dl.pdf"), ["#20 8450FM"], ["8450FM install"])));
        http.Routes["https://mfr.test/sink.pdf"] = (HttpStatusCode.OK, File.ReadAllBytes(CutSheetPdfs.Make(_dir.Combine("sink.pdf"), ["#20 SINK-200"])));
        claude.Answer = req => req.PromptId switch
        {
            CutSheetPrompts.FindPdfId when req.Parts.OfType<Toolbox.Claude.TextPart>().First().Text.Contains("8450FM") => FakeClaude.Candidates("https://mfr.test/8450fm.pdf"),
            CutSheetPrompts.FindPdfId when req.Parts.OfType<Toolbox.Claude.TextPart>().First().Text.Contains("SINK-200") => FakeClaude.Candidates("https://mfr.test/sink.pdf"),
            CutSheetPrompts.FindPdfId => FakeClaude.Candidates(),
            CutSheetPrompts.AiSpecId => FakeClaude.AiSpecJson,
            _ => throw new InvalidOperationException(req.PromptId),
        };
        var items = new[]
        {
            Item("HW-10", "Hardware", "Cam Lock", "Olympus Lock", "961"),
            Item("HW-2", "Hardware", "Drawer Slide", "Knape & Vogt", "8450FM"),
            Item("MTL-3", "Material", "Blackened Steel", "Edge Construction Specialties", "", "Satin"),
            Item("PL-1", "Plumbing", "Bar Sink", "Acme", "SINK-200"),
            Item("HW-7", "Hardware", "Grommet", "PLEASE SPECIFY", "PLEASE SPECIFY"),
        };

        var res = await b.BuildAsync(ctx, items, "Waldorf Test");

        Assert.Equal(["HW-10"], res.FromLibrary);
        Assert.Equal(["HW-2", "PL-1"], res.Downloaded);
        Assert.Equal(["MTL-3"], res.AiGenerated);
        Assert.Single(res.Skipped);
        Assert.StartsWith("HW-7", res.Skipped[0]);
        Assert.Equal(["cutsheets.review=approved"], log.Gates);
        Assert.True(log.Cost > 0);

        // gate listed every item with its planned source
        var gate = Assert.Single(host.Reviewed);
        Assert.Equal(["Library", "Download", "AI GEN", "Download", "Skip"], gate.Rows.Select(r => r["Source"]));
        Assert.DoesNotContain("Pages", gate.ReadOnlyColumns);
        Assert.DoesNotContain("Highlight", gate.ReadOnlyColumns);

        // output paths
        var mh = p.PathOf(FolderStandard.MaterialsHardware);
        Assert.True(File.Exists(Path.Combine(mh, "Hardware Cutsheets", "HW-10 Cam Lock.pdf")));
        Assert.True(File.Exists(Path.Combine(mh, "Hardware Cutsheets", "HW-2 Drawer Slide.pdf")));
        Assert.True(File.Exists(Path.Combine(mh, "Material Product Data", "MTL-3 Blackened Steel.pdf")));
        Assert.True(File.Exists(Path.Combine(mh, "Appliances and Plumbing Cutsheets", "PL-1 Bar Sink.pdf")));
        Assert.True(File.Exists(Path.Combine(mh, "WALDORF TEST - Materials Submittal.pdf")));
        var hwSub = Path.Combine(mh, "WALDORF TEST - Hardware Submittal.pdf");
        Assert.True(File.Exists(hwSub));
        Assert.True(File.Exists(Path.Combine(mh, "Cut Sheet Items.csv")));

        // combine order: natural tag order, hardware + plumbing in the hardware set (HW-2 2 pages, HW-10 1, PL-1 1)
        using (var d = _pdf.Open(hwSub))
        {
            var firstWords = Enumerable.Range(0, d.PageCount).Select(i => d.Words(i).Where(w => w.Box.Y < 30).OrderBy(w => w.Box.X).First().Text).ToList();
            Assert.Equal(["HW-2", "HW-2", "HW-10", "PL-1"], firstWords);
        }

        // library: additive, new entries + files
        var after = CutSheetLibrary.Load(lib);
        Assert.Equal(4, after.Entries.Count);
        Assert.Contains(after.Entries, e => e.Type == "AI" && File.Exists(after.FullPath(e)));
        Assert.Contains(after.Entries, e => e.Model == "8450FM" && e.SourceUrl == "https://mfr.test/8450fm.pdf" && e.File.StartsWith(@"PDFs\Hardware\"));
        Assert.Contains(after.Entries, e => e.Model == "SINK-200" && e.File.StartsWith(@"PDFs\Plumbing\"));

        // items csv
        var rows = Csv.Parse(File.ReadAllText(Path.Combine(mh, "Cut Sheet Items.csv")));
        Assert.Equal(CutSheetBuilder.ItemsCsvColumns, rows[0]);
        Assert.Equal(["MTL-3", "HW-2", "HW-7", "HW-10", "PL-1"], rows.Skip(1).Select(r => r[0]));

        // a second run finds everything in the library and archives the old outputs
        host.Reviewed.Clear();
        var res2 = await b.BuildAsync(ctx, items, "Waldorf Test");
        Assert.Equal(4, res2.FromLibrary.Count);
        Assert.Contains(res2.Outputs, o => o.ArchivedTo is not null && o.TargetPath.EndsWith("HW-2 Drawer Slide.pdf"));
    }

    [Fact]
    public async Task Build_GateEdits_SkipAndPages_AndCancelWritesNothing()
    {
        var (b, claude, _, ctx, host, log, p, lib) = Rig();
        CutSheetPdfs.Make(Path.Combine(lib, @"PDFs\Hardware\KV.pdf"), ["#20 8450FM"], ["8450FM page two"]);
        CutSheetPdfs.Make(Path.Combine(lib, @"PDFs\Hardware\OLY.pdf"), ["953"]);
        CutSheetPdfs.Library(lib,
            ("KV-8450FM", "MFR", "KNAPE & VOGT", "8450FM", "SLIDE", "Hardware", @"PDFs\Hardware\KV.pdf"),
            ("OLY", "MFR", "OLYMPUS LOCK", "953", "CAM LOCK", "Hardware", @"PDFs\Hardware\OLY.pdf"));
        var items = new[] { Item("HW-1", "Hardware", "Slide", "Knape & Vogt", "8450FM"), Item("HW-2", "Hardware", "Lock", "Olympus Lock", "953") };

        host.OnReview = t => new ReviewResult(false, t);
        var cancelled = await b.BuildAsync(ctx, items, "T");
        Assert.Empty(cancelled.Outputs);
        Assert.False(Directory.Exists(p.PathOf(FolderStandard.MaterialsHardware)));

        host.OnReview = t =>
        {
            t[0].Rows[0]["Pages"] = "2";
            t[0].Rows[1]["Source"] = "Skip";
            return new ReviewResult(true, t);
        };
        var res = await b.BuildAsync(ctx, items, "T");
        Assert.Equal(["HW-1"], res.FromLibrary);
        Assert.Equal("HW-2: skipped at review", res.Skipped.Single());
        Assert.Empty(claude.Requests);
        var sheet = Path.Combine(p.PathOf(FolderStandard.MhHardwareCutsheets), "HW-1 Slide.pdf");
        using var d = _pdf.Open(sheet);
        Assert.Equal(1, d.PageCount);
        Assert.Contains("page two", Text(_pdf, sheet, 0));
        Assert.Contains(log.Gates, g => g.StartsWith("cutsheets.review=approved with"));
    }

    // ---------------- importer ----------------

    [Fact]
    public async Task Importer_CopiesMissingEntries_NeverOverwrites()
    {
        var old = _dir.Combine("old");
        CutSheetPdfs.Make(Path.Combine(old, @"PDFs\Hardware\A.pdf"), ["A"]);
        CutSheetPdfs.Make(Path.Combine(old, @"PDFs\Hardware\B.pdf"), ["B old"]);
        CutSheetPdfs.Make(Path.Combine(old, @"PDFs\Hardware\C.pdf"), ["C"]);
        File.WriteAllText(Path.Combine(old, "AI-D.json"), FakeClaude.AiSpecJson);
        Directory.CreateDirectory(Path.Combine(old, "AI"));
        File.Move(Path.Combine(old, "AI-D.json"), Path.Combine(old, @"AI\AI-D.json"));
        CutSheetPdfs.Library(old,
            ("A", "MFR", "ACME", "1", "A", "Hardware", @"PDFs\Hardware\A.pdf"),
            ("B", "MFR", "ACME", "2", "B", "Hardware", @"PDFs\Hardware\B.pdf"),
            ("C", "MFR", "ACME", "3", "C", "Hardware", @"PDFs\Hardware\C.pdf"),
            ("AI-D", "AI", "ACME", "4", "D", "Materials", @"AI\AI-D.json"),
            ("E", "MFR", "ACME", "5", "E", "Hardware", @"PDFs\Hardware\missing.pdf"));
        var oldSha = Directory.GetFiles(old, "*", SearchOption.AllDirectories).ToDictionary(f => f, Toolbox.Tests.Pdf.TestPdf.Sha);

        var neu = _dir.Combine("new");
        CutSheetPdfs.Make(Path.Combine(neu, @"PDFs\Hardware\B.pdf"), ["B new, kept"]);
        CutSheetPdfs.Make(Path.Combine(neu, @"PDFs\Hardware\C.pdf"), ["C different file"]);
        CutSheetPdfs.Library(neu, ("B", "MFR", "ACME", "2", "B NEW", "Hardware", @"PDFs\Hardware\B.pdf"));
        var bSha = Toolbox.Tests.Pdf.TestPdf.Sha(Path.Combine(neu, @"PDFs\Hardware\B.pdf"));
        var cSha = Toolbox.Tests.Pdf.TestPdf.Sha(Path.Combine(neu, @"PDFs\Hardware\C.pdf"));

        var rep = await LibraryImporter.ImportAsync(old, neu, new SafeFileWriter());
        Assert.Equal(["A", "AI-D"], rep.Added.OrderBy(x => x));
        Assert.Equal(["B"], rep.SkippedExisting);
        Assert.Single(rep.Conflicts);          // C: file name taken by a different file
        Assert.Single(rep.MissingFiles);       // E
        Assert.Equal(bSha, Toolbox.Tests.Pdf.TestPdf.Sha(Path.Combine(neu, @"PDFs\Hardware\B.pdf")));
        Assert.Equal(cSha, Toolbox.Tests.Pdf.TestPdf.Sha(Path.Combine(neu, @"PDFs\Hardware\C.pdf")));
        Assert.DoesNotContain(rep.Writes, w => w.ArchivedTo is not null && !w.TargetPath.EndsWith("library.csv"));
        var lib = CutSheetLibrary.Load(neu);
        Assert.Equal("B NEW", lib.Find("B")!.Description);
        Assert.Equal(["A", "AI-D", "B"], lib.Entries.Select(e => e.Key));
        Assert.All(oldSha, kv => Assert.Equal(kv.Value, Toolbox.Tests.Pdf.TestPdf.Sha(kv.Key))); // source untouched

        var again = await LibraryImporter.ImportAsync(old, neu, new SafeFileWriter());
        Assert.Empty(again.Added);
    }

    // ---------------- prompts ----------------

    [Fact]
    public void Prompts_AreRegistered_WithWebSearchAndKnownSources()
    {
        var item = Item("HW-1", "Hardware", "Slide", "Knape & Vogt", "8450FM");
        var find = CutSheetPrompts.FindManufacturerPdf(item);
        Assert.Equal("cutsheets.find-manufacturer-pdf", find.PromptId);
        Assert.Equal("1", find.PromptVersion);
        Assert.Equal("standard", find.Tier);
        Assert.True(find.AllowWebSearch);
        Assert.Contains("berensonhardware.com", find.System);
        Assert.Contains("3 MB", find.System);
        var ai = CutSheetPrompts.AiSpecSheet(item);
        Assert.Equal("cutsheets.ai-spec", ai.PromptId);
        Assert.Contains("(verify)", ai.System);
        Assert.True(Toolbox.Claude.JsonSchemaValidator.IsValid(FakeClaude.AiSpecJson, ai.JsonSchema));
        var s = AiSpec.Parse(FakeClaude.AiSpecJson);
        Assert.Equal(3, s.Specifications.Count);
        Assert.Equal(s.ToJson(), AiSpec.Parse(s.ToJson()).ToJson());
    }

    [Fact]
    public void Helpers_PagesHighlightNaturalOrderAndFolders()
    {
        Assert.Equal([1, 3], PageSpec.Parse("1,3", 3));
        Assert.Equal([1, 2], PageSpec.Parse("1-2", 2));
        Assert.Equal([1, 2], PageSpec.Parse("", 2));
        Assert.Empty(PageSpec.Parse("5", 2));
        var h = HighlightSpec.Parse("ZCP-600;p1:0.068,0.368,0.300,0.024");
        Assert.Equal(["ZCP-600"], h.Terms);
        Assert.Equal(new HighlightBox(1, 0.068, 0.368, 0.3, 0.024), h.Boxes.Single());
        Assert.True(HighlightSpec.Parse("NONE").None);
        Assert.Equal(["HW-2", "HW-10", "HW-10A"], new[] { "HW-10A", "HW-10", "HW-2" }.OrderBy(CutSheetCategories.NaturalKey, StringComparer.Ordinal));
        Assert.Equal(FolderStandard.MhAppliancesPlumbing, CutSheetCategories.FolderKey("Appliances"));
        Assert.Equal(FolderStandard.MhMaterialData, CutSheetCategories.FolderKey("Materials"));
        Assert.Equal(FolderStandard.MhHardwareCutsheets, CutSheetCategories.FolderKey("Hardware"));
        Assert.NotNull(PromptRegistry.Default.Get(CutSheetPrompts.AiSpecId));
    }
}
