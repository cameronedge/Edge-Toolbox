using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.App.Services;
using Toolbox.Core;
using Xunit;

namespace Toolbox.Tests.Shell;

public class BrandingTests
{
    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        error?.Throw();
    }

    [Fact]
    public void App_icon_resource_loads_with_every_size()
    {
        RunSta(() =>
        {
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack; // registers the pack:// scheme
            var info = Application.GetResourceStream(new Uri(Brand.IconUri));
            Assert.NotNull(info);
            using var s = info.Stream;
            var decoder = BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var sizes = decoder.Frames.Select(f => f.PixelWidth).OrderBy(x => x).ToArray();
            Assert.Equal([16, 24, 32, 48, 64, 128, 256], sizes);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Each_palette_has_the_logo_images(bool dark)
    {
        RunSta(() =>
        {
            var palette = (ResourceDictionary)Application.LoadComponent(
                new Uri($"/Toolbox;component/Views/Palette.{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative));
            var logo = Assert.IsType<DrawingImage>(palette["Tb.LogoImage"]);
            var chrome = Assert.IsType<DrawingImage>(palette["Tb.ChromeLogoImage"]);
            Assert.Equal(64, logo.Width, 3);
            Assert.Equal(64, chrome.Height, 3);
            // The theme variant: blue-gray body on light surfaces, sky body on dark ones.
            var body = ((DrawingGroup)logo.Drawing).Children.OfType<GeometryDrawing>().Skip(1).First();
            Assert.Equal(dark ? Color.FromRgb(0x7F, 0xA6, 0xC9) : Color.FromRgb(0x4A, 0x62, 0x78), ((SolidColorBrush)body.Brush).Color);
        });
    }

    [Fact]
    public void Main_window_shows_the_edge_kit_name_and_icon()
    {
        RunSta(() =>
        {
            var path = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"tbx-settings-{Guid.NewGuid():N}")).FullName;
            try
            {
                using var sp = AppServices.Build(new JsonSettingsStore(path));
                var window = sp.GetRequiredService<MainWindow>();
                Assert.Equal("Edge Kit", window.Title);
                Assert.NotNull(window.Icon);
                Assert.Equal("Edge Kit", ((TextBlock)window.FindName("HeaderName")).Text);
                Assert.IsType<Image>(window.FindName("HeaderLogo"));
                window.Close();
            }
            finally { Directory.Delete(path, true); }
        });
    }
}
