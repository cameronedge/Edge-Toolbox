using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.Core;
using Toolbox.Tools.CutSheets;

namespace Toolbox.Tests.Shell;

public class CutSheetWiringTests
{
    [Fact]
    public void Real_CutSheetBuilder_resolves_from_app_services()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"tbx-cs-{Guid.NewGuid():N}")).FullName;
        try
        {
            using var sp = AppServices.Build(new JsonSettingsStore(root));
            var builder = sp.GetRequiredService<ICutSheetBuilder>();
            Assert.IsType<CutSheetBuilder>(builder);
        }
        finally { Directory.Delete(root, true); }
    }
}
