using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Toolbox.Core;

namespace Toolbox.App.ViewModels.Admin;

/// <summary>One house rule: the company value, and the open project's override (if any).</summary>
public sealed partial class HouseRuleRow : ObservableObject
{
    public HouseRuleRow(PropertyInfo prop, object? company, object? project, bool overridden)
    {
        Property = prop;
        IsBool = prop.PropertyType == typeof(bool);
        CompanyText = Format(company);
        CompanyBool = company is true;
        ProjectText = Format(project);
        ProjectBool = project is true;
        Overridden = overridden;
    }

    public PropertyInfo Property { get; }
    public string Name => Property.Name;
    public bool IsBool { get; }
    public bool IsText => !IsBool;

    [ObservableProperty] public partial string CompanyText { get; set; }
    [ObservableProperty] public partial bool CompanyBool { get; set; }
    [ObservableProperty] public partial bool Overridden { get; set; }
    [ObservableProperty] public partial string ProjectText { get; set; }
    [ObservableProperty] public partial bool ProjectBool { get; set; }

    private static string Format(object? v) => v switch
    {
        double d => d.ToString(CultureInfo.InvariantCulture),
        null => "",
        _ => v.ToString() ?? "",
    };

    public JsonNode? CompanyJson() => ToJson(CompanyBool, CompanyText, "company");
    public JsonNode? ProjectJson() => ToJson(ProjectBool, ProjectText, "project");

    private JsonNode? ToJson(bool b, string text, string which)
    {
        if (IsBool) return JsonValue.Create(b);
        if (Property.PropertyType == typeof(double))
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? JsonValue.Create(d)
                : throw new FormatException($"{Name} ({which}): \"{text}\" isn't a number.");
        return JsonValue.Create(text.Trim());
    }
}

public sealed record ProjectOverrideSummary(string Project, string Overrides);

/// <summary>
/// House rules editor (admin). Company standard is saved to &lt;CompanySharedFolder&gt;\Toolbox Admin\house-rules.json
/// and project overrides to &lt;project&gt;\Drafting\1 Shop CAD Files\_Assets\_Toolbox\rules.json, both through ISafeFileWriter (old file archived).
/// </summary>
public sealed partial class HouseRulesEditorViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly HouseRulesService _rules;
    private readonly ISafeFileWriter _writer;
    private readonly ISettingsStore _settings;
    private readonly IAdminLog _adminLog;
    private readonly IProjectContext? _project;
    private HouseRules _company = new();

    public HouseRulesEditorViewModel(HouseRulesService rules, ISafeFileWriter writer, ISettingsStore settings,
        IAdminLog adminLog, IProjectContext? project)
    {
        _rules = rules; _writer = writer; _settings = settings; _adminLog = adminLog; _project = project;
        Load();
    }

    public static IReadOnlyList<PropertyInfo> RuleProperties { get; } = typeof(HouseRules)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanWrite && p.PropertyType != typeof(Dictionary<string, string>))
        .ToList();

    public ObservableCollection<HouseRuleRow> Rows { get; } = [];
    public ObservableCollection<ProjectOverrideSummary> ProjectOverrides { get; } = [];
    public bool HasProject => _project is not null;
    public string ProjectName => _project?.Name ?? "(no project open)";
    public string? CompanyFile => HouseRulesService.CompanyFile(_settings.Load().CompanySharedFolder);
    public bool CanSaveCompany => CompanyFile is not null;
    public string CompanyFileText => CompanyFile ?? "Set the company shared folder in Settings to save the company standard.";

    [ObservableProperty] public partial string Status { get; private set; } = "";

    public void Load()
    {
        _company = _rules.Company();
        var merged = _project is not null ? _rules.ForProject(_project) : _company;
        var overridden = _project is not null
            ? new HashSet<string>(_rules.ProjectOverrides(_project), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Rows.Clear();
        foreach (var p in RuleProperties)
            Rows.Add(new HouseRuleRow(p, p.GetValue(_company), p.GetValue(merged), overridden.Contains(p.Name)));

        ProjectOverrides.Clear();
        foreach (var root in _settings.Load().RecentProjects)
        {
            try
            {
                var pc = ProjectLocator.TryOpen(root);
                if (pc is null) continue;
                var names = _rules.ProjectOverrides(pc);
                if (names.Count > 0) ProjectOverrides.Add(new ProjectOverrideSummary(pc.Name, string.Join(", ", names)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        var warn = _rules.Warnings.Count > 0 ? " Warnings: " + string.Join(" ", _rules.Warnings) : "";
        Status = (overridden.Count == 0 ? "" : $"{ProjectName} overrides {overridden.Count} rule(s).") + warn;
    }

    /// <summary>The company standard as JSON (all rules, Extra kept as it was).</summary>
    public JsonObject CompanyJson()
    {
        var o = new JsonObject();
        foreach (var r in Rows) o[r.Name] = r.CompanyJson();
        o[nameof(HouseRules.Extra)] = JsonSerializer.SerializeToNode(_company.Extra);
        return o;
    }

    /// <summary>The project overrides: only ticked rules, plus any other keys already in the project file.</summary>
    public JsonObject ProjectOverridesJson()
    {
        var o = ReadProjectFile() ?? new JsonObject();
        foreach (var r in Rows)
        {
            foreach (var k in o.Select(p => p.Key).Where(k => string.Equals(k, r.Name, StringComparison.OrdinalIgnoreCase)).ToList())
                o.Remove(k);
            if (r.Overridden) o[r.Name] = r.ProjectJson();
        }
        return o;
    }

    [RelayCommand]
    public async Task SaveCompanyAsync()
    {
        try
        {
            var file = CompanyFile ?? throw new InvalidOperationException("The company shared folder isn't set.");
            var res = await _writer.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(CompanyJson().ToJsonString(Json)));
            _adminLog.Record("houserules.company.save", detail: res.ArchivedTo is null ? "created" : "updated");
            Load();
            Status = "Company standard saved" + (res.ArchivedTo is null ? "." : "; the previous file was archived.");
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or SafeWriteException or IOException or UnauthorizedAccessException)
        {
            Status = "Not saved: " + e.Message;
        }
    }

    [RelayCommand]
    public async Task SaveProjectAsync()
    {
        try
        {
            if (_project is null) throw new InvalidOperationException("Open a project first.");
            var res = await _rules.SaveProjectOverridesAsync(_project, ProjectOverridesJson(), _writer);
            _adminLog.Record("houserules.project.save", _project.Name,
                string.Join(",", Rows.Where(r => r.Overridden).Select(r => r.Name)));
            Load();
            Status = $"Overrides for {_project.Name} saved" + (res.ArchivedTo is null ? "." : "; the previous rules.json was archived.");
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or SafeWriteException or IOException or UnauthorizedAccessException)
        {
            Status = "Not saved: " + e.Message;
        }
    }

    [RelayCommand]
    private void Reload() => Load();

    private JsonObject? ReadProjectFile()
    {
        if (_project is null) return null;
        try
        {
            var f = HouseRulesService.ProjectFile(_project);
            return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
