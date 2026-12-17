using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Toolbox.Documents.Cad;

public sealed record PopulateRow(int Row, string FileName, string XrefName, bool Ok);

public sealed record PopulateResult(
    ScheduleKind Kind,
    /// <summary>The edited schedule in the work folder: commit it to &lt;_Assets&gt;\&lt;schedule&gt; with ISafeFileWriter.</summary>
    string WorkSchedulePath,
    /// <summary>Where the work copy belongs in the project.</summary>
    string TargetSchedulePath,
    int Detached,
    IReadOnlyList<PopulateRow> Rows,
    IReadOnlyList<string> Warnings,
    string Log,
    TimeSpan Elapsed)
{
    public bool AllOk => Rows.All(r => r.Ok) && File.Exists(WorkSchedulePath);
}

public sealed record XrefInfo(string Name, string Path, bool Resolved);

/// <summary>
/// Port of the populate-schedules-in-cad skill: XREFs every entry DWG of _Assets\Finishes (Hardware)
/// into "Finish Schedule.dwg" ("Hardware Schedule.dwg"), one per row slot, nothing else drawn.
/// <list type="bullet">
/// <item>Natural tag order (HW-2 before HW-10), "_*" files skipped; row i at X 0, Y -0.53125 - i * 0.290451.</item>
/// <item>Re-runnable: XREFs whose path points into the entry folder are detached first; others are left alone.
///       -XREF Detach takes a wildcard, so names are escaped with a backquote (# @ . * ? ~ [ ] - , `).</item>
/// <item>XREF names drop , ; = &lt; &gt; / \ " : ? * | ` (attach as "name=path"); the files are not renamed.</item>
/// <item>Paths are stored relative (REFPATHTYPE 1: ".\Finishes\..."). XREFs go on layer "Annotation" (else 0) and the
///       current layer (usually "Non-Plot Full Bleed") is restored. The schedule is saved at CANNOSCALE 1:1, or the
///       annotative entry text draws at the host's scale (8x at 1-1/2"=1'-0").</item>
/// </list>
/// The schedule is edited as a copy in a mirror of _Assets inside the work folder (schedule + entry copies), so the
/// relative paths come out exactly as they will be in the project. The caller commits <see cref="PopulateResult.WorkSchedulePath"/>.
/// </summary>
public sealed class SchedulePopulator(ICadRunner runner)
{
    public double FirstRowTop { get; init; } = -0.53125;
    public double RowHeight { get; init; } = 0.290451;
    public int Slots { get; init; } = 55;
    public string Layer { get; init; } = "Annotation";
    public string AnnoScale { get; init; } = "1:1";
    public bool Overlay { get; init; }

    public static string ScheduleFileName(ScheduleKind kind) =>
        kind == ScheduleKind.Finish ? "Finish Schedule.dwg" : "Hardware Schedule.dwg";

    private const string DetachDefun = """
        (defun psc-esc (s / i ch r) (setq i 1 r "")
          (while (<= i (strlen s)) (setq ch (substr s i 1))
            (if (vl-string-search ch "#@.*?~[]-,`") (setq r (strcat r "`" ch)) (setq r (strcat r ch))) (setq i (1+ i))) r)
        (defun psc-detach (fold / b p xl)
          (setq b (tblnext "BLOCK" T))
          (while b
            (if (and (= 4 (logand 4 (cdr (assoc 70 b)))) (setq p (cdr (assoc 1 b)))
                     (vl-string-search (strcat (strcase fold) "\\") (strcase (vl-string-translate "/" "\\" p))))
              (setq xl (cons (cdr (assoc 2 b)) xl)))
            (setq b (tblnext "BLOCK")))
          (foreach n xl (command "_.-XREF" "_Detach" (psc-esc n)))
          (princ (strcat "\nPSC" "#detached " (itoa (length xl)))) (princ))
        """;

    /// <summary>Entry DWGs of a folder in natural tag order, skipping "_*" (templates).</summary>
    public static IReadOnlyList<string> EntryFiles(string entryFolder) =>
        Directory.Exists(entryFolder)
            ? Directory.EnumerateFiles(entryFolder, "*.dwg")
                .Where(f => !Path.GetFileName(f).StartsWith('_'))
                .OrderBy(f => Lisp.NaturalKey(Path.GetFileNameWithoutExtension(f)), StringComparer.Ordinal)
                .ToList()
            : [];

    /// <summary>The Core Console script (exposed for tests and support). Files must already be in order.</summary>
    public string BuildScript(string folderName, IReadOnlyList<string> entryPaths)
    {
        var sb = new StringBuilder();
        foreach (var l in new[]
                 {
                     "(setvar \"CMDECHO\" 0)", "(setvar \"FILEDIA\" 0)", "(setvar \"REFPATHTYPE\" 1)", "(setvar \"OSMODE\" 0)",
                     Lisp.OneLine(DetachDefun), $"(psc-detach {Lisp.Str(folderName)})",
                     "(setq psc-cl (getvar \"CLAYER\"))",
                     $"(setvar \"CLAYER\" (if (tblsearch \"LAYER\" {Lisp.Str(Layer)}) {Lisp.Str(Layer)} \"0\"))",
                 })
            sb.AppendLine(l);
        var mode = Overlay ? "_Overlay" : "_Attach";
        for (var i = 0; i < entryPaths.Count; i++)
        {
            var y = Lisp.Num(FirstRowTop - i * RowHeight);
            var xn = Lisp.XrefName(Path.GetFileNameWithoutExtension(entryPaths[i]));
            sb.AppendLine($"(command \"_.-XREF\" \"{mode}\" {Lisp.Str(xn + "=" + entryPaths[i])} \"0,{y}\" \"1\" \"1\" \"0\")");
            // the marker is built with strcat so the echoed source line never matches it
            sb.AppendLine($"(progn (princ (strcat \"\\nPSC\" \"#row {i + 1} \" (if (tblsearch \"BLOCK\" {Lisp.Str(xn)}) \"OK\" \"FAIL\"))) (princ))");
        }
        sb.AppendLine("(setvar \"CLAYER\" psc-cl)");
        sb.AppendLine($"(setvar \"CANNOSCALE\" {Lisp.Str(AnnoScale)})");
        sb.AppendLine("(command \"_.QSAVE\")");
        sb.AppendLine("(command \"_.QUIT\" \"_Y\")");
        return sb.ToString();
    }

    /// <param name="assetsFolder">The project's _Assets folder (read only here).</param>
    /// <param name="entryFiles">Entry DWGs to attach; default = the *.dwg in _Assets\Finishes (Hardware). They are copied
    /// into the work mirror, so entries still in a work folder (not yet committed) work too, as long as they will be
    /// committed under the same names.</param>
    public async Task<PopulateResult> PopulateAsync(ScheduleKind kind, string assetsFolder, string workFolder,
        IReadOnlyList<string>? entryFiles = null, CancellationToken ct = default)
    {
        var folderName = ScheduleEntryWriter.FolderName(kind);
        var schedName = ScheduleFileName(kind);
        var source = Path.Combine(assetsFolder, schedName);
        if (!File.Exists(source)) throw new FileNotFoundException($"{schedName} not found in _Assets.", source);

        var warnings = new List<string>();
        var entries = (entryFiles ?? EntryFiles(Path.Combine(assetsFolder, folderName)))
            .Where(f => !Path.GetFileName(f).StartsWith('_'))
            .OrderBy(f => Lisp.NaturalKey(Path.GetFileNameWithoutExtension(f)), StringComparer.Ordinal)
            .ToList();
        if (entries.Count > Slots)
            warnings.Add($"{folderName} has {entries.Count} entries but the schedule has {Slots} rows; the extras run below the table.");
        var dupNames = entries.GroupBy(f => Lisp.XrefName(Path.GetFileNameWithoutExtension(f)), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var d in dupNames) warnings.Add($"Two entry files give the same XREF name \"{d}\"; only one will attach.");

        // Mirror of _Assets in the work folder: schedule + Finishes\ (Hardware\) copies.
        var mirror = Path.Combine(workFolder, "_Assets-" + folderName);
        var mirrorEntries = Path.Combine(mirror, folderName);
        Directory.CreateDirectory(mirrorEntries);
        var workSchedule = Path.Combine(mirror, schedName);
        if (File.Exists(workSchedule)) throw new InvalidOperationException($"\"{workSchedule}\" already exists; use a fresh work folder.");
        File.Copy(source, workSchedule);
        var mirrored = new List<string>();
        foreach (var e in entries)
        {
            var dst = Path.Combine(mirrorEntries, Path.GetFileName(e));
            if (!File.Exists(dst)) File.Copy(e, dst);
            mirrored.Add(dst);
        }

        var sw = Stopwatch.StartNew();
        var before = File.GetLastWriteTimeUtc(workSchedule);
        var result = await runner.RunScriptAsync(workSchedule, BuildScript(folderName, mirrored), mirror, ct);
        sw.Stop();

        var log = result.Log;
        var det = Regex.Match(log, @"PSC#detached (\d+)");
        var rows = mirrored.Select((f, i) => new PopulateRow(i + 1, Path.GetFileName(f),
            Lisp.XrefName(Path.GetFileNameWithoutExtension(f)),
            Regex.IsMatch(log, $@"PSC#row {i + 1} OK(\s|$)"))).ToList();
        if (File.GetLastWriteTimeUtc(workSchedule) <= before)
            warnings.Add($"{schedName} was not saved by AutoCAD (see the Core Console log).");

        return new PopulateResult(kind, workSchedule, source, det.Success ? int.Parse(det.Groups[1].Value) : 0,
            rows, warnings, log, sw.Elapsed);
    }

    /// <summary>
    /// Lists the XREFs of a drawing: name, saved path and whether it resolved. Runs on the drawing where it is
    /// (relative paths need its real folder) and never saves it.
    /// </summary>
    public static async Task<IReadOnlyList<XrefInfo>> ListXrefsAsync(ICadRunner runner, string dwg, string workFolder,
        CancellationToken ct = default)
    {
        const string script = """
            (setvar "CMDECHO" 0)
            (progn (setq b (tblnext "BLOCK" T)) (while b (if (= 4 (logand 4 (cdr (assoc 70 b)))) (princ (strcat "\nXR" "#" (cdr (assoc 2 b)) "|" (cond ((cdr (assoc 1 b))) ("")) "|" (if (= 32 (logand 32 (cdr (assoc 70 b)))) "R" "U") "#END"))) (setq b (tblnext "BLOCK"))) (princ))
            (command "_.QUIT" "_Y")
            """;
        var r = await runner.RunScriptAsync(dwg, script, workFolder, ct);
        return Regex.Matches(r.Log, @"XR#(.*?)\|(.*?)\|([RU])#END")
            .Select(m => new XrefInfo(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value == "R"))
            .ToList();
    }
}
