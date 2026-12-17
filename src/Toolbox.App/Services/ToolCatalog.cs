using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App.Stubs;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;

namespace Toolbox.App.Services;

/// <summary>
/// The tools the ribbon shows. Real tools are discovered by scanning Toolbox.Tools for non-abstract
/// <see cref="ITool"/> classes (created with ActivatorUtilities, so any registered service can be a
/// constructor parameter). A shell placeholder stays only for an agreed Id (<see cref="ToolIds"/>) that no
/// real tool provides yet. A tool that fails to construct is skipped and reported in <see cref="Errors"/>.
/// </summary>
public sealed class ToolCatalog
{
    public ToolCatalog(IServiceProvider services, IReadOnlyList<Type> toolTypes, IEnumerable<ITool> placeholders)
    {
        var real = new List<ITool>();
        var errors = new List<string>();
        foreach (var t in toolTypes)
        {
            try { real.Add((ITool)services.GetRequiredService(t)); }
            catch (Exception ex) { errors.Add($"{t.FullName}: {(ex.InnerException ?? ex).Message}"); }
        }
        Tools = Merge(real, placeholders, errors);
        Errors = errors;
    }

    public IReadOnlyList<ITool> Tools { get; }
    public IReadOnlyList<string> Errors { get; }

    public static bool IsPlaceholder(ITool tool) => tool is PlaceholderTool;

    /// <summary>Real tools first win their Id; placeholders fill only the Ids still missing. Ribbon order applied.</summary>
    public static IReadOnlyList<ITool> Merge(IEnumerable<ITool> real, IEnumerable<ITool> placeholders, IList<string>? errors = null)
    {
        var byId = new Dictionary<string, ITool>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in real)
        {
            if (!byId.TryAdd(t.Info.Id, t))
                errors?.Add($"Duplicate tool Id \"{t.Info.Id}\": {t.GetType().FullName} ignored (kept {byId[t.Info.Id].GetType().FullName}).");
        }
        foreach (var p in placeholders) byId.TryAdd(p.Info.Id, p);
        return byId.Values
            .OrderBy(t => t.Info.Department)
            .ThenBy(t => Rank(t.Info.Id))
            .ThenBy(t => t.Info.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static int Rank(string id)
    {
        for (int i = 0; i < ToolIds.Order.Count; i++)
            if (string.Equals(ToolIds.Order[i], id, StringComparison.OrdinalIgnoreCase)) return i;
        return int.MaxValue;
    }

    /// <summary>Concrete, public, non-generic classes implementing <typeparamref name="T"/>.</summary>
    public static IReadOnlyList<Type> Discover<T>(params Assembly[] assemblies) =>
        assemblies.Distinct()
            .SelectMany(SafeTypes)
            .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } &&
                        (t.IsPublic || t.IsNestedPublic) && typeof(T).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

    private static IEnumerable<Type> SafeTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.OfType<Type>(); }
    }

    /// <summary>The shell placeholders (one per agreed beta-1 Id).</summary>
    public static IReadOnlyList<ITool> Placeholders() =>
    [
        new FinishHardwarePackagePlaceholder(),
        new DoorSchedulePlaceholder(),
        new ShopDrawingReviewPlaceholder(),
        new WoPackageBuilderPlaceholder(),
        new DrawingHyperlinkerPlaceholder(),
    ];

    /// <summary>
    /// Registers every discovered tool type (singleton, ActivatorUtilities), the cut sheet builder, and the catalog.
    /// </summary>
    public static void Register(IServiceCollection s, IReadOnlyList<Type> toolTypes, IReadOnlyList<Type> cutSheetBuilders)
    {
        foreach (var t in toolTypes)
            s.AddSingleton(t, sp => ActivatorUtilities.CreateInstance(sp, t));

        // One builder: the discovered implementation if any (W2), else a stand-in that explains it's missing.
        var builder = cutSheetBuilders.FirstOrDefault();
        if (builder is not null) s.AddSingleton(typeof(ICutSheetBuilder), sp => ActivatorUtilities.CreateInstance(sp, builder));
        else s.AddSingleton<ICutSheetBuilder, MissingCutSheetBuilder>();

        s.AddSingleton(sp => new ToolCatalog(sp, toolTypes, Placeholders()));
    }
}

/// <summary>Used until a real <see cref="ICutSheetBuilder"/> is merged into Toolbox.Tools.</summary>
public sealed class MissingCutSheetBuilder : ICutSheetBuilder
{
    public Task<CutSheetRunResult> BuildAsync(ToolRunContext ctx, IReadOnlyList<CutSheetItem> items, string projectName,
        CancellationToken ct = default) =>
        throw new NotSupportedException("The cut sheet builder isn't part of this build yet.");
}
