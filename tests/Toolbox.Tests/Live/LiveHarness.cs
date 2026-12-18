using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;

namespace Toolbox.Tests.Live;

/// <summary>A live run spends real money: skipped unless TOOLBOX_LIVE=1 (and, optionally, TOOLBOX_LIVE_RUN names this test).</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute([System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        if (Environment.GetEnvironmentVariable("TOOLBOX_LIVE") != "1")
            Skip = "Live Claude run (spends money): set TOOLBOX_LIVE=1 to run.";
        else if (Environment.GetEnvironmentVariable("TOOLBOX_LIVE_RUN") is { Length: > 0 } only &&
                 !only.Split(',').Any(o => name.Contains(o.Trim(), StringComparison.OrdinalIgnoreCase)))
            Skip = $"TOOLBOX_LIVE_RUN={only} does not select {name}.";
    }
}

public sealed class LiveBudgetException(string message) : ClaudeException(message);

/// <summary>
/// Persistent spend ledger (_out\live\cost-ledger.json) across every live run. Each billed response is priced
/// independently from its usage (tokens, cache read/write, web searches) with the list prices in
/// <see cref="ClaudePriceTable"/> (checked against platform.claude.com pricing, 2026-12-18).
/// </summary>
internal sealed class LiveLedger
{
    public const decimal TotalCap = 8.00m;
    private readonly string _file;
    private readonly object _gate = new();
    public List<Entry> Entries { get; }

    public sealed record Entry(string Run, string PromptId, string Model, long In, long Out, long CacheW, long CacheR, long Searches,
        string Stop, decimal Cost, DateTime At);

    public LiveLedger(string file)
    {
        _file = file;
        Entries = File.Exists(file) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file)) ?? [] : [];
    }

    public decimal Spent { get { lock (_gate) return Entries.Sum(e => e.Cost); } }
    public decimal RunSpent(string run) { lock (_gate) return Entries.Where(e => e.Run == run).Sum(e => e.Cost); }

    public void Add(Entry e)
    {
        lock (_gate)
        {
            Entries.Add(e);
            File.WriteAllText(_file, JsonSerializer.Serialize(Entries, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static readonly Regex UsageRx = new(@"model=(?<m>\S+) in=(?<i>\d+) out=(?<o>\d+) cacheW=(?<w>\d+) cacheR=(?<r>\d+)(?: ws=(?<s>\d+))?(?: stop=(?<stop>\S*))?");

    /// <summary>Records one "usage" event from <see cref="ClaudeClient.Events"/> (one billed response).</summary>
    public void OnEvent(string run, ClaudeEvent e, Action<string> log)
    {
        if (e.Kind != "usage") { log($"[claude {e.Kind}] {e.PromptId} {e.Detail}"); return; }
        var m = UsageRx.Match(e.Detail);
        if (!m.Success) { log($"[ledger] unparsed usage: {e.Detail}"); return; }
        long L(string g) => m.Groups[g].Success ? long.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        var model = m.Groups["m"].Value;
        var cost = ClaudePriceTable.Cost(model, L("i"), L("o"), L("w"), L("r"), L("s"));
        if (!ClaudePriceTable.IsKnown(model)) log($"[ledger] WARNING: model {model} not in the price table (priced conservatively).");
        Add(new Entry(run, e.PromptId, model, L("i"), L("o"), L("w"), L("r"), L("s"), m.Groups["stop"].Value, cost, DateTime.Now));
        log($"[usage] {e.PromptId} {model} in={L("i")} out={L("o")} cw={L("w")} cr={L("r")} ws={L("s")} stop={m.Groups["stop"].Value} ${cost:0.0000} (run ${RunSpent(run):0.000}, total ${Spent:0.000})");
    }

    public string Summary(string? run = null)
    {
        lock (_gate)
        {
            var rows = Entries.Where(e => run is null || e.Run == run).ToList();
            var sb = new StringBuilder();
            foreach (var g in rows.GroupBy(e => (e.Run, e.PromptId, e.Model)))
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"{g.Key.Run,-14} {g.Key.PromptId,-38} {g.Key.Model,-18} n={g.Count(),3} in={g.Sum(e => e.In),9} out={g.Sum(e => e.Out),7} cw={g.Sum(e => e.CacheW),8} cr={g.Sum(e => e.CacheR),8} ws={g.Sum(e => e.Searches),3} ${g.Sum(e => e.Cost),8:0.0000}");
            foreach (var g in rows.GroupBy(e => e.Run))
                sb.AppendLine(CultureInfo.InvariantCulture, $"RUN {g.Key}: ${g.Sum(e => e.Cost):0.0000} over {g.Count()} responses");
            sb.AppendLine(CultureInfo.InvariantCulture, $"TOTAL (all runs): ${Entries.Sum(e => e.Cost):0.0000} of ${TotalCap:0.00} cap");
            return sb.ToString();
        }
    }
}

/// <summary>
/// The real client behind a spend guard: before each request it adds a worst-case estimate (input tokens from the
/// request parts at the model's input price + MaxTokens at the output price + web search) to what was already spent
/// and refuses the call if that could pass the run cap or the $8 total.
/// </summary>
internal sealed class MeteredClaude(ClaudeClient inner, LiveLedger ledger, string run, decimal runCap, Action<string> log) : IClaudeClient
{
    public int Refused { get; private set; }
    public List<string> RefusedPrompts { get; } = [];

    public async Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        var est = Estimate(request);
        decimal spent = ledger.Spent, runSpent = ledger.RunSpent(run);
        if (spent + est > LiveLedger.TotalCap || runSpent + est > runCap)
        {
            Refused++;
            lock (RefusedPrompts) RefusedPrompts.Add(request.PromptId);
            log($"[budget] REFUSED {request.PromptId}: est ${est:0.000}, run ${runSpent:0.000}/{runCap:0.00}, total ${spent:0.000}/{LiveLedger.TotalCap:0.00}");
            throw new LiveBudgetException($"Live budget: {request.PromptId} not sent (estimate ${est:0.00}).");
        }
        log($"[ask] {request.PromptId} v{request.PromptVersion} tier={request.Tier} model={inner.ModelFor(request.Tier)} images={request.Parts.OfType<ImagePart>().Count()} " +
            $"max={request.MaxTokens} effort={request.Effort} web={request.AllowWebSearch} est<=${est:0.000}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var res = await inner.AskAsync(request, ct).ConfigureAwait(false);
            log($"[ok] {request.PromptId} {sw.Elapsed.TotalSeconds:0}s json={res.Json.Length} chars");
            return res;
        }
        catch (Exception ex)
        {
            log($"[fail] {request.PromptId} {sw.Elapsed.TotalSeconds:0}s {ex.GetType().Name}: {ex.Message}" +
                (ex is ClaudeInvalidOutputException io ? " | " + string.Join("; ", io.Errors.Take(5)) : ""));
            throw;
        }
    }

    public decimal Estimate(ClaudeRequest r)
    {
        var p = ClaudePriceTable.For(inner.ModelFor(r.Tier));
        long tokens = (r.System.Length + r.JsonSchema.Length) / 3 + 600;
        foreach (var part in r.Parts)
            tokens += part switch
            {
                TextPart t => t.Text.Length / 3 + 10,
                ImagePart i => ImageTokens(i.Png) + 20,
                _ => 0,
            };
        decimal cost = tokens * p.InputPerMTok / 1_000_000m + r.MaxTokens * p.OutputPerMTok / 1_000_000m;
        if (r.AllowWebSearch) cost += 5 * ClaudePriceTable.WebSearchPerRequest + 60_000 * p.InputPerMTok / 1_000_000m;
        return Math.Round(cost, 4);
    }

    /// <summary>PNG header size -> image tokens (w*h/750, capped at the high-res maximum).</summary>
    public static long ImageTokens(byte[] png)
    {
        if (png.Length < 24) return 1600;
        long w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        return Math.Min(w * h / 750, 4800);
    }
}

/// <summary>Caps the cut sheet run to the first N items (a mix of hardware and materials with a maker named).</summary>
internal sealed class CappedCutSheets(ICutSheetBuilder inner, int cap, Action<string> log) : ICutSheetBuilder
{
    public Task<CutSheetRunResult> BuildAsync(ToolRunContext ctx, IReadOnlyList<CutSheetItem> items, string projectName, CancellationToken ct = default)
    {
        bool Named(CutSheetItem i) => i.Mfr.Length > 0 && !i.Mfr.Contains("SPECIFY", StringComparison.OrdinalIgnoreCase);
        var hw = items.Where(i => !CutSheetCategories.IsMaterial(i.Category) && Named(i)).Take(3);
        var mat = items.Where(i => CutSheetCategories.IsMaterial(i.Category) && Named(i)).Take(2);
        var pick = hw.Concat(mat).ToList();
        foreach (var i in items) if (pick.Count < cap && !pick.Contains(i)) pick.Add(i);
        pick = pick.Take(cap).ToList();
        log($"[cutsheets] capped {items.Count} -> {pick.Count}: {string.Join(", ", pick.Select(p => $"{p.Tag} ({p.Category}; {p.Mfr} {p.Model})"))}");
        return inner.BuildAsync(ctx, pick, projectName, ct);
    }
}

/// <summary>Accepts default answers and approves every gate unchanged unless an edit is scripted; saves each gate's tables as JSON.</summary>
internal sealed class ScriptedHost(string gateDir, Action<string> log, Func<string, IReadOnlyList<ReviewTable>, bool>? edit = null) : IToolHost
{
    private int _n;
    public List<(string Gate, IReadOnlyList<ReviewTable> Tables)> Gates { get; } = [];

    public void Progress(string message, double? fraction = null) => log($"[progress] {message}");

    public Task<string> AskAsync(Question question, CancellationToken ct = default)
    {
        var a = question.Options.FirstOrDefault() ?? "";
        log($"[ask-user] {question.Id}: {question.Text} -> {a}");
        return Task.FromResult(a);
    }

    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
    {
        Directory.CreateDirectory(gateDir);
        var n = Interlocked.Increment(ref _n);
        var name = $"{n:00}-{Regex.Replace(gate, @"[^\w.-]+", "_")}";
        Save(Path.Combine(gateDir, name + ".json"), gate, tables);
        bool approve = edit?.Invoke(gate, tables) ?? true;
        if (edit is not null) Save(Path.Combine(gateDir, name + ".answer.json"), gate, tables);
        Gates.Add((gate, tables));
        log($"[gate] {gate}: {string.Join(", ", tables.Select(t => $"{t.Title} ({t.Rows.Count} rows, {t.Flags.Count} flags)"))} -> {(approve ? "approved" : "declined")}");
        return Task.FromResult(new ReviewResult(approve, tables));
    }

    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default)
    {
        log($"[confirm] {message} -> yes");
        return Task.FromResult(true);
    }

    private static void Save(string path, string gate, IReadOnlyList<ReviewTable> tables) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            gate,
            tables = tables.Select(t => new { t.Title, t.Columns, t.Rows, Flags = t.Flags.ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), v => v.Value), t.ReadOnlyColumns }),
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}

internal sealed class LiveScope(Action<string> log) : IRunScope
{
    public string RunId { get; } = Guid.NewGuid().ToString("N")[..8];
    public List<string> Warnings { get; } = [];
    public List<WriteResult> Outputs { get; } = [];
    public void Input(string path) => log($"[log] input {path}");
    public void Output(WriteResult result) { Outputs.Add(result); log($"[log] output {result.TargetPath}"); }
    public void Gate(string gate, string decision) => log($"[log] gate {gate} = {decision}");
    public void Warning(string message) { Warnings.Add(message); log($"[log] WARNING {message}"); }
    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) => log($"[log] usage {model} {inputTokens}/{outputTokens} ${costUsd:0.0000}");
    public void Complete() => log("[log] complete");
    public void Fail(Exception ex) => log($"[log] FAIL {ex.GetType().Name}: {ex.Message}");
    public void Dispose() { }
}

/// <summary>
/// Real services composed by <see cref="AppServices.Build"/> (key: CredentialKeyStore -> ClaudeClient key provider, as
/// the app does), with a settings store under _out\live\settings (never the user's settings.json), the cut sheet library
/// redirected under _out\live, and the Claude client metered.
/// </summary>
internal sealed class LiveRun : IDisposable
{
    public const string Root = @"C:\dev\Toolbox-fixtures\_out\live";
    public static readonly LiveLedger Ledger = new(Path.Combine(Root, "cost-ledger.json"));

    private readonly StreamWriter _logFile;
    public string Name { get; }
    public string Dir { get; }
    public ServiceProvider Services { get; }
    public MeteredClaude Claude { get; private set; } = null!;
    public ScriptedHost Host { get; }
    public LiveScope Scope { get; }

    public LiveRun(string name, decimal runCap, Func<string, IReadOnlyList<ReviewTable>, bool>? edit = null, int cutSheetCap = 5)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
            throw new InvalidOperationException("ANTHROPIC_API_KEY is set; live runs must use the Credential Manager key only.");
        Name = name;
        Dir = Path.Combine(Root, name);
        Directory.CreateDirectory(Dir);
        _logFile = new StreamWriter(Path.Combine(Dir, $"run-{DateTime.Now:yyyyMMdd-HHmmss}.log")) { AutoFlush = true };

        // Settings: a private copy under _out\live (KeySource and model overrides mirrored read-only from the user's file).
        var real = new JsonSettingsStore().Load();
        var store = new JsonSettingsStore(Path.Combine(Root, "settings"));
        Directory.CreateDirectory(Path.Combine(Root, "cutsheet-lib"));
        store.Save(new AppSettings
        {
            KeySource = real.KeySource,
            ModelOverrides = real.ModelOverrides,
            CompanySharedFolder = null,
            CutSheetLibrary = Path.Combine(Root, "cutsheet-lib"),
        });

        Services = AppServices.Build(store, s =>
        {
            s.AddSingleton<IClaudeClient>(sp =>
            {
                var c = sp.GetRequiredService<ClaudeClient>();
                c.Events = e => Ledger.OnEvent(name, e, Log);
                return Claude = new MeteredClaude(c, Ledger, name, runCap, Log);
            });
            s.AddSingleton<ICutSheetBuilder>(sp => new CappedCutSheets(
                (ICutSheetBuilder)ActivatorUtilities.CreateInstance(sp, typeof(CutSheetBuilder)), cutSheetCap, Log));
        });
        Host = new ScriptedHost(Path.Combine(Dir, "gates"), Log, edit);
        Scope = new LiveScope(Log);
        Log($"== live run {name}: cap ${runCap:0.00}, spent so far ${Ledger.Spent:0.000} of ${LiveLedger.TotalCap:0.00}");
    }

    public void Log(string line)
    {
        lock (_logFile) _logFile.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
    }

    public T Tool<T>() where T : ITool => Services.GetRequiredService<T>();

    public async Task<ToolOutcome> RunAsync(ITool tool, IProjectContext project, Dictionary<string, string> inputs, Dictionary<string, string>? options = null)
    {
        _ = Services.GetRequiredService<IClaudeClient>(); // create the metered client before the tool asks
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = inputs,
            Host = Host,
            Log = Scope,
            Writer = Services.GetRequiredService<ISafeFileWriter>(),
            WorkFolder = Services.GetRequiredService<IWorkspace>().NewRunFolder(tool.Info.Id),
            Options = options ?? [],
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var outcome = await tool.RunAsync(ctx);
            Log($"== outcome ok={outcome.Ok} in {sw.Elapsed.TotalMinutes:0.0} min: {outcome.Summary}");
            foreach (var o in outcome.Outputs) Log($"   output {o.TargetPath}");
            return outcome;
        }
        catch (Exception ex)
        {
            Log($"== EXCEPTION after {sw.Elapsed.TotalMinutes:0.0} min: {ex}");
            throw;
        }
        finally
        {
            Log("== cost\n" + Ledger.Summary(Name));
            if (Claude is { Refused: > 0 }) Log($"== budget refused {Claude.Refused} request(s): {string.Join(", ", Claude.RefusedPrompts)}");
            File.WriteAllText(Path.Combine(Root, "costs.txt"), Ledger.Summary());
        }
    }

    public void Report(string text)
    {
        File.WriteAllText(Path.Combine(Dir, "report.txt"), text);
        Log("== report\n" + text);
    }

    public void Dispose()
    {
        Services.Dispose();
        _logFile.Dispose();
    }
}
