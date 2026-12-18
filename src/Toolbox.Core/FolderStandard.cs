namespace Toolbox.Core;

/// <summary>The Edge project folder standard (docs/01-SPEC.md section 3). Keys are stable identifiers.</summary>
public static class FolderStandard
{
    public const string Architecturals = "arch";
    public const string ArchPdfs = "arch.pdfs";
    public const string ArchDrawings = "arch.pdfs.drawings";
    public const string WoPackages = "arch.wopackages";
    public const string ShopCad = "shopcad";
    public const string Assets = "assets";
    public const string AssetsFinishes = "assets.finishes";
    public const string AssetsHardware = "assets.hardware";
    public const string ShopPdf = "shoppdf";
    public const string InternalRedlines = "redlines.internal";
    public const string ExternalRedlines = "redlines.external";
    public const string MaterialsHardware = "mh";
    public const string MhMaterialData = "mh.materials";
    public const string MhHardwareCutsheets = "mh.hardware";
    public const string MhAppliancesPlumbing = "mh.appliances";
    public const string Narratives = "narratives";
    public const string ToolboxData = "toolbox";

    public static readonly IReadOnlyDictionary<string, string> RelativePaths = new Dictionary<string, string>
    {
        [Architecturals] = @"Drafting\0 Architecturals",
        [ArchPdfs] = @"Drafting\0 Architecturals\PDFs",
        [ArchDrawings] = @"Drafting\0 Architecturals\PDFs\Drawings",
        [WoPackages] = @"Drafting\0 Architecturals\WO Packages",
        [ShopCad] = @"Drafting\1 Shop CAD Files",
        [Assets] = @"Drafting\1 Shop CAD Files\_Assets",
        [AssetsFinishes] = @"Drafting\1 Shop CAD Files\_Assets\Finishes",
        [AssetsHardware] = @"Drafting\1 Shop CAD Files\_Assets\Hardware",
        [ShopPdf] = @"Drafting\2 Shop PDF Files",
        [InternalRedlines] = @"Drafting\3 Internal Redlines",
        [ExternalRedlines] = @"Drafting\4 External Redlines",
        [MaterialsHardware] = @"Drafting\6 Materials & Hardware",
        [MhMaterialData] = @"Drafting\6 Materials & Hardware\Material Product Data",
        [MhHardwareCutsheets] = @"Drafting\6 Materials & Hardware\Hardware Cutsheets",
        [MhAppliancesPlumbing] = @"Drafting\6 Materials & Hardware\Appliances and Plumbing Cutsheets",
        [Narratives] = @"Drafting\8 Narratives",
        [ToolboxData] = @"Drafting\1 Shop CAD Files\_Assets\_Toolbox",
    };

    /// <summary>Where early builds kept app data (the project root). Moved to <see cref="ToolboxData"/> on open.</summary>
    public const string LegacyToolboxRelative = "_Toolbox";
}
