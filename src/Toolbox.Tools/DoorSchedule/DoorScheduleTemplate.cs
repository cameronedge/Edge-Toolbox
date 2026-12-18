namespace Toolbox.Tools.DoorSchedule;

/// <summary>The Edge "Door Schedule Template.xlsx" shipped with the app (embedded copy of the door-schedule skill's template).</summary>
public static class DoorScheduleTemplate
{
    public const string ResourceName = "Toolbox.Tools.Templates.Door Schedule Template.xlsx";

    public static Stream Open() =>
        typeof(DoorScheduleTemplate).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException("Door schedule template resource is missing.");
}
