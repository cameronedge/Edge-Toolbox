using System.Windows;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;

namespace Toolbox.App.Services;

/// <summary>Runs an action on the UI thread inside the app; runs it directly without one (headless tests).</summary>
internal static class UiPost
{
    public static void Post(Action action)
    {
        if (Application.Current?.Dispatcher is { } d)
        {
            if (d.CheckAccess()) action();
            else d.BeginInvoke(action);
        }
        else action();
    }
}

/// <summary>
/// Forwards everything to the real run scope and reports each Claude call's cost as it is logged
/// (every tool's Claude spend goes through <c>IRunScope.Usage</c>), for the progress card's running total.
/// </summary>
public sealed class LiveRunScope(IRunScope inner, Action<decimal> onCost) : IRunScope
{
    public IRunScope Inner => inner;
    public string RunId => inner.RunId;
    public void Input(string path) => inner.Input(path);
    public void Input(string path, string? role) => inner.Input(path, role);
    public void Output(WriteResult result) => inner.Output(result);
    public void Gate(string gate, string decision) => inner.Gate(gate, decision);
    public void Warning(string message) => inner.Warning(message);
    public void Complete() => inner.Complete();
    public void Fail(Exception ex) => inner.Fail(ex);
    public void Dispose() => inner.Dispose();
    public void Estimate(decimal lowUsd, decimal highUsd) => inner.Estimate(lowUsd, highUsd);

    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd)
    {
        inner.Usage(model, inputTokens, outputTokens, costUsd);
        try { onCost(costUsd); } catch { /* the meter never breaks a run */ }
    }
}

/// <summary>Tool-side structured progress, marshalled to the page's progress card.</summary>
public sealed class PageStepProgress(Action<Action> post, Func<ViewModels.RunProgressViewModel> target) : IStepProgress
{
    public void Report(string step, int current, int total) => post(() => target().Report(step, current, total));
    public void Working(string step) => post(() => target().Working(step));
}

/// <summary>Whether a tool calls Claude (its constructor takes a Claude client), for the budget question.</summary>
public static class ToolClaudeUse
{
    public static bool UsesClaude(ITool tool) =>
        tool.GetType().GetConstructors().Any(c => c.GetParameters().Any(p => typeof(IClaudeClient).IsAssignableFrom(p.ParameterType)));
}
