using System.Text.Json;
using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Materials;
using Toolbox.Tools.DoorSchedule;

namespace Toolbox.Tests.DoorSchedule;

/// <summary>An in-memory arch set: pages with a sheet number and words at given spots.</summary>
internal sealed class FakePdfDoc(string path, IReadOnlyList<(string Sheet, IReadOnlyList<PdfWord> Words)> pages) : IPdfDocument
{
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    public List<(int Page, int Width, RectPt? Region)> Renders { get; } = [];
    public string Path => path;
    public int PageCount => pages.Count;
    public (double Width, double Height) PageSize(int pageIndex) => (3024, 2160);
    public Task<byte[]> RenderPngAsync(int pageIndex, int widthPx, RectPt? region = null, CancellationToken ct = default)
    {
        lock (Renders) Renders.Add((pageIndex, widthPx, region));
        return Task.FromResult(Png);
    }
    public IReadOnlyList<PdfWord> Words(int pageIndex) => pages[pageIndex].Words;
    public string? SheetNumber(int pageIndex) => pages[pageIndex].Sheet;
    public Task PrefetchAsync(CancellationToken ct = default) => Task.CompletedTask;
    public void Dispose() { }

    /// <summary>Words laid out left to right, 60 pt apart, rows 30 pt apart.</summary>
    public static List<PdfWord> Layout(int page, params string[] texts)
    {
        var list = new List<PdfWord>();
        double x = 100, y = 200;
        foreach (var t in texts)
        {
            foreach (var word in t.Split(' '))
            {
                list.Add(new PdfWord(word, page, new RectPt(x, y, 8 * word.Length, 10)));
                x += 8 * word.Length + 6;
            }
            x += 60;
            if (x > 2300) { x = 100; y += 30; }
        }
        return list;
    }
}

internal sealed class FakePdfService(FakePdfDoc doc) : IPdfService
{
    public IPdfDocument Open(string path) => doc;
    public Task ExtractPagesAsync(string source, IReadOnlyList<int> pages, string destTemp, CancellationToken ct = default) => throw new NotSupportedException();
    public Task MergeAsync(IReadOnlyList<string> sources, string destTemp, CancellationToken ct = default) => throw new NotSupportedException();
}

/// <summary>
/// Canned Claude answers built from golden-hotel.json, the known-good door schedule: the extraction says what the arch
/// sheet says (named sets in words, no handing), the handing reader answers per crop, the scope check finds U-06's limits.
/// </summary>
internal static class GoldenCanned
{
    public static readonly HashSet<string> NamedPassage = ["210A"];
    public static readonly HashSet<string> NamedPrivacy = ["210B", "223A"];
    /// <summary>Not shown on the plans in the fake set, so the stack below must supply it.</summary>
    public const string HiddenTag = "303A";

    private static readonly Regex Generated = new(@"^Arch set = [A-Z ]+ SET; carried as Set #\d+;?\s*|^Handing per L\d stack.*$");

    /// <summary>A v3 door schedule answer for <paramref name="doors"/> (default: all of them), with a door_types table.</summary>
    public static string Doors(DoorScheduleData g, IReadOnlyList<DoorOpening>? doors = null, bool more = false, bool first = true, double confidence = 0.95)
    {
        doors ??= g.Doors;
        var types = doors.Select(d => (d.Description, d.Frame)).Distinct().ToList();
        string Key(DoorOpening d) => "T" + (types.IndexOf((d.Description, d.Frame)) + 1);
        return JsonSerializer.Serialize(new
        {
            sheet = "A10.00",
            door_types = types.Select((t, i) => new { key = "T" + (i + 1), description = t.Description, frame = t.Frame }),
            doors = doors.Select(d => new
            {
                door = d.Door, unit = d.Unit, unit_type = d.UnitType, level = d.Level, area = d.Area, location = d.Location,
                width = d.Width, height = d.Height, thickness = d.Thickness, slabs = d.Slabs, rating = d.Rating, type = Key(d),
                hardware_set = NamedPassage.Contains(d.Door) ? "PASSAGE SET" : NamedPrivacy.Contains(d.Door) ? "PRIVACY SET" : d.Hw.TrimStart('#'),
                handing = "",
                comments = Generated.Replace(d.Notes, ""),
                confidence,
            }),
            more,
            general_notes = first ? new[] { "All levers: Assa Abloy Spree Series RV lever, 619" } : [],
            reviewer_notes = Array.Empty<string>(),
        });
    }

    /// <summary>The paging the tool asked for: the row limit and the rows already read.</summary>
    public static (int Limit, HashSet<string> Read) Paging(ClaudeRequest r)
    {
        var text = FakeClaude.TextOf(r);
        var limit = int.Parse(Regex.Match(text, @"Return at most (\d+)").Groups[1].Value);
        var m = Regex.Match(text, @"do not return them again: (.*?)\. Set more");
        var read = m.Success ? m.Groups[1].Value.Split(", ").ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return (limit, read);
    }

    /// <summary>Answers a door schedule part the way the prompt asks: the next openings not yet read, up to the limit.</summary>
    public static string DoorsPart(DoorScheduleData g, ClaudeRequest r)
    {
        var (limit, read) = Paging(r);
        var rest = g.Doors.Where(d => !read.Contains(d.Door)).ToList();
        return Doors(g, rest.Take(limit).ToList(), more: rest.Count > limit, first: read.Count == 0);
    }

    public static string Sets(DoorScheduleData g) => JsonSerializer.Serialize(new
    {
        sets = g.Sets.Select(s => new
        {
            label = "HARDWARE SET " + s.Set,
            number = s.Set!.TrimStart('#'),
            subtitle = s.Subtitle,
            sheet_tally = s.Set == "#2" ? 16 : (int?)null,
            items = s.Items.Select(i => new { qty = i.Qty, desc = i.Desc, catalog = i.Catalog, finish = i.Finish, mfr = i.Mfr, note = i.Note.StartsWith("ADDED SCOPE - NOT ALLOWED") ? "" : i.Note }),
        }),
        more = false,
        general_notes = new[] { "Existing connector / bath doors to receive new RV lever" },
        extra_blocks = g.ExtraBlocks.Select(b => new
        {
            title = b.Title, subtitle = b.Subtitle,
            items = b.Items.Select(i => new { qty = i.Qty, desc = i.Desc, catalog = i.Catalog, finish = i.Finish, mfr = i.Mfr, note = i.Note }),
        }),
        reviewer_notes = Array.Empty<string>(),
    });

    public const string Scope = """
        {"scope_lines":[{"code":"U-06","text":"Pre-hung wood doors w/ hardware; 16 thumb turns; no gasketing"}],
         "mismatches":[{"item":"Thumb turns","schedule_count":"18","scope_count":"16","sheet_tally":"16","scope_code":"U-06","message":"two more privacy sets on the schedule"}],
         "added_scope":[{"set":"#1","item_desc":"Gasketing, self-adhesive","scope_code":"U-06"},{"set":"#2","item_desc":"Gasketing, self-adhesive","scope_code":"U-06"}],
         "separate_assemblies":[{"door":"223B","reason":"HM frame rated pair, not pre-hung"}],
         "notes":[]}
        """;

    /// <summary>Answers the handing reader with the golden handing of every door listed in the request.</summary>
    public static string Handing(DoorScheduleData g, ClaudeRequest r)
    {
        var text = FakeClaude.TextOf(r);
        var doors = text.Split('\n').Skip(1).Select(l => l.Split(" | ")[0].Trim()).Where(t => t.Length > 0).ToList();
        return JsonSerializer.Serialize(new
        {
            doors = doors.Select(t =>
            {
                var d = g.Doors.Single(x => x.Door == t);
                return new { door = t, handing = d.Handing, swing = d.Handing.EndsWith('R') ? "toward" : "away", confidence = 0.9, note = "" };
            }),
        });
    }

    public static Func<ClaudeRequest, string> Answer(DoorScheduleData g) => r => r.PromptId switch
    {
        DoorPrompts.ExtractDoorsId => DoorsPart(g, r),
        DoorPrompts.ExtractSetsId => Sets(g),
        DoorPrompts.HandingId => Handing(g, r),
        DoorPrompts.ScopeId => Scope,
        _ => throw new InvalidOperationException("unexpected prompt " + r.PromptId),
    };

    /// <summary>A fake Golden Hotel set: index, A10.00, the enlarged plans (as the real set has them) and one elevation sheet.</summary>
    public static FakePdfDoc Pdf(DoorScheduleData g, string path = @"C:\fake\Golden.pdf")
    {
        var tags = g.Doors.Select(d => d.Door).ToArray();
        string[][] plans =
        [
            ["A01.14", "223A", "223B", "224A", "200B", "200A"], ["A01.15", "213B", "213A"], ["A01.16", "212A", "212B", "210B", "210A"],
            ["A01.17", "201A", "201B", "203B", "203A"], ["A01.18", "323A", "324A", "300B", "300A"], ["A01.19", "313B", "313A"],
            ["A01.20", "312A", "312B"], ["A01.21", "301A", "301B", "303B"], ["A01.22", "410A", "412B", "412A"], ["A01.23", "400B", "400A"],
        ];
        var pages = new List<(string, IReadOnlyList<PdfWord>)>
        {
            ("A00.01", FakePdfDoc.Layout(0, "SHEET INDEX", "A10.00 DOOR SCHEDULE AND DETAILS", "A10.01 INTERIOR SCHEDULES")),
            ("A10.00", FakePdfDoc.Layout(1, [.. new[] { "DOOR SCHEDULE", "HARDWARE SET #1", "HARDWARE SET #2", "HARDWARE SET #3" }, .. tags])),
        };
        foreach (var p in plans) pages.Add((p[0], FakePdfDoc.Layout(pages.Count, ["ENLARGED PLAN", .. p[1..]])));
        pages.Add(("A05.06", FakePdfDoc.Layout(pages.Count, "ONKK2 ENLARGED FURNITURE PLAN", "200B")));
        return new FakePdfDoc(path, pages);
    }
}
