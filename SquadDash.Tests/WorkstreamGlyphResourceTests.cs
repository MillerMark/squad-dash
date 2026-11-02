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

    // Fingerprints of the supplied clipboard payloads, before importing into MainWindow.
    [TestCase("TargetIcon", "12B4DB941C6083BD3C9C99DBE83EAC3578E2781F6FABBAD58A1FC71A1FF8DBC3")]
    [TestCase("Workstream", "2E74E5D3C0200DE864F72216FBEC13FFA2E1A938B038A51042421CB45FD22000")]
    public void Resource_PreservesExactSuppliedGeometryAndFills(string key, string expectedHash)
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
                Is.EqualTo(new[] { Color.FromRgb(255, 37, 37), Colors.White, Color.FromRgb(255, 37, 37) }));
            Assert.That(paths.All(path => path.Data.Bounds.Width > 0), Is.True);
        });
    }

    [Test]
    public void WorkstreamResource_TracksDynamicThemeBrushWithoutSharingVisualParents()
    {
        var first = LoadResource("Workstream");
        var second = LoadResource("Workstream");
        var host = new StackPanel();
        host.Children.Add(first);
        host.Children.Add(second);

        foreach (var brush in new[] { Brushes.Gold, Brushes.DarkOrange })
        {
            host.Resources["PriorityMid"] = brush;
            host.Measure(new Size(800, 800));
            host.Arrange(new Rect(host.DesiredSize));
            foreach (var glyph in new[] { first, second })
            {
                var paths = ((Canvas)glyph.Child).Children.Cast<ShapePath>().ToArray();
                Assert.That(paths, Has.Length.EqualTo(2));
                foreach (var path in paths)
                {
                    Assert.That(path.Fill, Is.SameAs(brush));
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
