using System.Diagnostics;
using System.Text;

namespace Toolbox.Documents.Cad;

public enum ScheduleKind { Finish, Hardware }

/// <summary>One row of the materials list. UnitOfMeasure / MaterialCode are used by hardware entries only.</summary>
public sealed record ScheduleEntryRow(string Tag, string Description, string? UnitOfMeasure = null, string? MaterialCode = null);

public sealed record ScheduleEntryFile(ScheduleEntryRow Row, string FileName, string WorkPath, bool Ok);

public sealed record ScheduleEntryBatch(
    ScheduleKind Kind, string OutFolder, IReadOnlyList<ScheduleEntryFile> Files, string Log, TimeSpan Elapsed)
{
    public bool AllOk => Files.All(f => f.Ok);
}

/// <summary>
/// Port of the schedule-to-dwg skill: one entry DWG per row, made from the Finish / Hardware Schedule
/// Entry template by changing only the block's attribute text, then SAVEAS "&lt;TAG&gt; &lt;short desc&gt;.dwg".
/// <list type="bullet">
/// <item>One Core Console run per template; the template is first copied into the work folder, so the
///       original (and its folder) is never opened or touched.</item>
/// <item>Attributes are set with entmod. An MText attribute holds its text in TWO group-1 codes (the
///       attribute's and the one after (101 . "Embedded Object")); both are replaced, and group 3
///       continuation chunks after the embedded marker are dropped.</item>
/// <item>DESCRIPTION's MText wrap width (embedded group 41) is set so text wraps before the cell line:
///       Finish 4.4576, Hardware 2.5955.</item>
/// <item>Hardware U/M gets a trailing period ("EA."); an empty MAT'L # keeps the template's M-XXXXXX.</item>
/// </list>
/// Output goes to <c>&lt;workFolder&gt;\Finishes</c> or <c>\Hardware</c>. Placing the files in the project is
/// the caller's job, through ISafeFileWriter.
/// </summary>
public sealed class ScheduleEntryWriter(ICadRunner runner)
{
    public static readonly IReadOnlyDictionary<ScheduleKind, double> WrapWidth = new Dictionary<ScheduleKind, double>
    {
        [ScheduleKind.Finish] = 4.4576,
        [ScheduleKind.Hardware] = 2.5955,
    };

    public static string FolderName(ScheduleKind kind) => kind == ScheduleKind.Finish ? "Finishes" : "Hardware";

    public int NameLength { get; init; } = 60;

    private const string Defun = """
        (defun s2d-set (vals / e d tg v nd emb)
          (setq e (entnext))
          (while e
            (setq d (entget e))
            (if (= (cdr (assoc 0 d)) "ATTRIB")
              (progn (setq tg (strcase (cdr (assoc 2 d))) v (assoc tg vals))
                (if v (progn
                  (setq nd nil emb nil)
                  (foreach p d
                    (cond ((and (= (car p) 101) (= (cdr p) "Embedded Object")) (setq emb T nd (cons p nd)))
                          ((= (car p) 1) (setq nd (cons (cons 1 (cdr v)) nd)))
                          ((and emb (= (car p) 3)))
                          (T (setq nd (cons p nd)))))
                  (entmod (reverse nd))))))
            (setq e (entnext e)))
          (setq e (entnext)) (entupd e) (princ))
        (defun s2d-wrap (w / e d nd emb)
          (setq e (entnext))
          (while e
            (setq d (entget e))
            (if (and (= (cdr (assoc 0 d)) "ATTRIB") (= (strcase (cdr (assoc 2 d))) "DESCRIPTION")
                     (member (quote (101 . "Embedded Object")) d))
              (progn (setq nd nil emb nil)
                (foreach p d
                  (cond ((and (= (car p) 101) (= (cdr p) "Embedded Object")) (setq emb T nd (cons p nd)))
                        ((and emb (= (car p) 41)) (setq nd (cons (cons 41 w) nd)))
                        (T (setq nd (cons p nd)))))
                (entmod (reverse nd))))
            (setq e (entnext e)))
          (setq e (entnext)) (entupd e) (princ))
        """;

    /// <summary>Attribute values for a row, as the skill maps them.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> AttributeValues(ScheduleKind kind, ScheduleEntryRow row)
    {
        var v = new List<KeyValuePair<string, string>> { new("TAG", row.Tag.Trim()), new("DESCRIPTION", row.Description.Trim()) };
        if (kind == ScheduleKind.Hardware)
        {
            var um = row.UnitOfMeasure?.Trim();
            if (!string.IsNullOrEmpty(um)) v.Add(new("U/M", um.EndsWith('.') ? um : um + "."));
            var mat = row.MaterialCode?.Trim();
            if (!string.IsNullOrEmpty(mat)) v.Add(new("M-CODE", mat));
        }
        return v;
    }

    /// <summary>The Core Console script for a batch (exposed for tests and support).</summary>
    public static string BuildScript(ScheduleKind kind, IReadOnlyList<(ScheduleEntryRow Row, string OutPath)> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("(setvar \"CMDECHO\" 0)");
        sb.AppendLine("(setvar \"FILEDIA\" 0)");
        sb.AppendLine(Lisp.OneLine(Defun));
        sb.AppendLine($"(s2d-wrap {Lisp.Num(WrapWidth[kind])})");
        foreach (var (row, outPath) in items)
        {
            var pairs = string.Join(" ", AttributeValues(kind, row).Select(p => $"(cons {Lisp.Str(p.Key)} {Lisp.Str(p.Value)})"));
            sb.AppendLine($"(s2d-set (list {pairs}))");
            sb.AppendLine($"(command \"_.SAVEAS\" \"\" {Lisp.Str(outPath.Replace('\\', '/'))})");
        }
        sb.AppendLine("(command \"_.QUIT\" \"_Y\")");
        return sb.ToString();
    }

    /// <summary>File names for the rows ("&lt;TAG&gt; &lt;desc&gt;.dwg"), duplicates numbered " (2)", " (3)".</summary>
    public IReadOnlyList<string> FileNames(IEnumerable<ScheduleEntryRow> rows)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var r in rows)
        {
            var baseName = Lisp.EntryFileName(r.Tag, r.Description, NameLength);
            var name = baseName;
            for (var n = 2; !seen.Add(name); n++) name = $"{baseName} ({n})";
            names.Add(name + ".dwg");
        }
        return names;
    }

    /// <summary>Writes one entry DWG per row into &lt;workFolder&gt;\Finishes or \Hardware.</summary>
    public async Task<ScheduleEntryBatch> WriteAsync(ScheduleKind kind, IReadOnlyList<ScheduleEntryRow> rows,
        string templatePath, string workFolder, CancellationToken ct = default)
    {
        var rowsWithTag = rows.Where(r => !string.IsNullOrWhiteSpace(r.Tag)).ToList();
        var outFolder = Path.Combine(workFolder, FolderName(kind));
        Directory.CreateDirectory(outFolder);
        if (rowsWithTag.Count == 0) return new ScheduleEntryBatch(kind, outFolder, [], "", TimeSpan.Zero);
        if (!File.Exists(templatePath)) throw new FileNotFoundException("Schedule entry template not found.", templatePath);

        var names = FileNames(rowsWithTag);
        var items = rowsWithTag.Select((r, i) => (Row: r, OutPath: Path.Combine(outFolder, names[i]))).ToList();
        var clash = items.FirstOrDefault(i => File.Exists(i.OutPath));
        if (clash.OutPath is not null) throw new InvalidOperationException($"\"{clash.OutPath}\" already exists in the work folder; use a fresh one.");

        // Run on a copy of the template so the original and its folder are never opened by AutoCAD.
        var tplDir = Path.Combine(workFolder, "_template-" + FolderName(kind));
        Directory.CreateDirectory(tplDir);
        var tplCopy = Path.Combine(tplDir, Path.GetFileName(templatePath));
        if (!File.Exists(tplCopy)) File.Copy(templatePath, tplCopy);

        var sw = Stopwatch.StartNew();
        var result = await runner.RunScriptAsync(tplCopy, BuildScript(kind, items), workFolder, ct);
        sw.Stop();

        var files = items.Select((it, i) => new ScheduleEntryFile(it.Row, names[i], it.OutPath, File.Exists(it.OutPath))).ToList();
        return new ScheduleEntryBatch(kind, outFolder, files, result.Log, sw.Elapsed);
    }

    /// <summary>
    /// Reads every ATTRIB (tag = value) of a drawing (opened read-only from a work copy). For checks and tests.
    /// </summary>
    public static async Task<IReadOnlyList<KeyValuePair<string, string>>> ReadAttributesAsync(
        ICadRunner runner, string dwg, string workFolder, CancellationToken ct = default)
    {
        var copyDir = Path.Combine(workFolder, "_read-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(copyDir);
        var copy = Path.Combine(copyDir, Path.GetFileName(dwg));
        File.Copy(dwg, copy);
        const string script = """
            (setvar "CMDECHO" 0)
            (progn (setq e (entnext)) (while e (setq d (entget e)) (if (= (cdr (assoc 0 d)) "ATTRIB") (princ (strcat "\nATT" "#" (cdr (assoc 2 d)) "=" (cdr (assoc 1 d)) "#END"))) (setq e (entnext e))) (princ))
            (command "_.QUIT" "_Y")
            """;
        var r = await runner.RunScriptAsync(copy, script, copyDir, ct);
        return System.Text.RegularExpressions.Regex.Matches(r.Log, @"ATT#(.*?)=(.*?)#END")
            .Select(m => new KeyValuePair<string, string>(m.Groups[1].Value, m.Groups[2].Value))
            .ToList();
    }
}
