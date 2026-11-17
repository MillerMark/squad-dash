using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;
using ShapePath = System.Windows.Shapes.Path;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class WorkstreamGlyphResourceTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    // Fingerprints preserve the supplied geometry with theme-aware fills.
    [TestCase("TargetIcon", "69E2BA7035CAFE26E010BE3CD2A9BB6E0DCB0B582DAE5111A7305C699FB1DD33")]
    [TestCase("Workstream", "2E74E5D3C0200DE864F72216FBEC13FFA2E1A938B038A51042421CB45FD22000")]
    public void Resource_PreservesExactSuppliedGeometryAndThemeFills(string key, string expectedHash)
    {
        var resource = ReadResource(key);
        var canvas = resource.Elements().Single();
        var parts = new List<string>
        {
            (string)canvas.Attribute("Width")!,
            (string)canvas.Attribute("Height")!
        };
        foreach (var path in canvas.Elements())
        {
            var geometry = path.Elements().Single().Elements().Single();
            parts.Add((string)path.Attribute("Fill")!);
            parts.Add((string?)geometry.Attribute("FillRule") ?? string.Empty);
            parts.Add((string)geometry.Attribute("Figures")!);
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
        Assert.Multiple(() =>
        {
            Assert.That(hash, Is.EqualTo(expectedHash));
            Assert.That((string?)resource.Attribute(Xaml + "Shared"), Is.EqualTo("False"));
        });
    }

    [TestCase(12)]
    [TestCase(16)]
    [TestCase(22)]
    public void TargetResource_LoadsRealWpfPathsAndScalesToRequestedHeight(double height)
    {
        var glyph = LoadResource("TargetIcon");
        glyph.Resources["PriorityMid"] = Brushes.DodgerBlue;
        glyph.Height = height;
        glyph.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        glyph.Arrange(new Rect(glyph.DesiredSize));
        var canvas = (Canvas)glyph.Child;
        var paths = canvas.Children.Cast<ShapePath>().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(glyph.ActualHeight, Is.EqualTo(height).Within(0.001));
            Assert.That(glyph.ActualWidth, Is.EqualTo(height).Within(0.001));
            Assert.That(paths, Has.Length.EqualTo(3));
            Assert.That(paths.Select(path => ((SolidColorBrush)path.Fill).Color),
                Is.EqualTo(new[] { Colors.DodgerBlue, Colors.White, Colors.DodgerBlue }));
            Assert.That(paths.All(path => path.Data.Bounds.Width > 0), Is.True);
        });
    }

    [TestCase("Workstream", 2)]
    [TestCase("TargetIcon", 3)]
    public void Resource_TracksDynamicThemeBrushWithoutSharingVisualParents(string key, int pathCount)
    {
        var first = LoadResource(key);
        var second = LoadResource(key);
        var host = new StackPanel();
        host.Children.Add(first);
        host.Children.Add(second);

        foreach (var brush in new[]
                 {
                     new SolidColorBrush(Color.FromRgb(0x25, 0x86, 0xE5)),
                     new SolidColorBrush(Color.FromRgb(0x0D, 0x87, 0xE9))
                 })
        {
            host.Resources["PriorityMid"] = brush;
            host.Measure(new Size(800, 800));
            host.Arrange(new Rect(host.DesiredSize));
            foreach (var glyph in new[] { first, second })
            {
                var paths = ((Canvas)glyph.Child).Children.Cast<ShapePath>().ToArray();
                Assert.That(paths, Has.Length.EqualTo(pathCount));
                for (var index = 0; index < paths.Length; index++)
                {
                    var path = paths[index];
                    if (key == "TargetIcon" && index == 1)
                        Assert.That(((SolidColorBrush)path.Fill).Color, Is.EqualTo(Colors.White));
                    else
                        Assert.That(path.Fill, Is.SameAs(brush));
                    if (key == "Workstream")
                        Assert.That(((PathGeometry)path.Data).FillRule, Is.EqualTo(FillRule.Nonzero));
                }
            }
        }
    }

    private static Viewbox LoadResource(string key)
    {
        var resource = ReadResource(key);
        resource.Attribute(Xaml + "Key")!.Remove();
        resource.Attribute(Xaml + "Shared")!.Remove();
        return (Viewbox)XamlReader.Parse(resource.ToString());
    }

    private static XElement ReadResource(string key)
    {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
             directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "SquadDash", "Themes", "WorkstreamIcons.xaml");
            if (File.Exists(path))
            {
                var document = XDocument.Load(path);
                return new XElement(document.Descendants().Single(element =>
                    (string?)element.Attribute(Xaml + "Key") == key));
            }
        }
        throw new FileNotFoundException("Could not locate Themes/WorkstreamIcons.xaml.");
    }
}
