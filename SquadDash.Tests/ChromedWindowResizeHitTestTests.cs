using System.Windows;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class ChromedWindowResizeHitTestTests
{
    private static readonly Size WindowSize = new(800, 600);
    private const double Thickness = ChromedWindow.DefaultResizeBorderThickness;

    [TestCase(0.0, 300.0, ChromedWindow.HTLEFT)]
    [TestCase(6.5, 300.0, ChromedWindow.HTLEFT)]
    [TestCase(799.0, 300.0, ChromedWindow.HTRIGHT)]
    [TestCase(793.5, 300.0, ChromedWindow.HTRIGHT)]
    [TestCase(400.0, 0.0, ChromedWindow.HTTOP)]
    [TestCase(400.0, 6.5, ChromedWindow.HTTOP)]
    [TestCase(400.0, 599.0, ChromedWindow.HTBOTTOM)]
    [TestCase(400.0, 593.5, ChromedWindow.HTBOTTOM)]
    [TestCase(0.0, 0.0, ChromedWindow.HTTOPLEFT)]
    [TestCase(15.0, 2.0, ChromedWindow.HTTOPLEFT)]
    [TestCase(2.0, 15.0, ChromedWindow.HTTOPLEFT)]
    [TestCase(799.0, 0.0, ChromedWindow.HTTOPRIGHT)]
    [TestCase(785.0, 2.0, ChromedWindow.HTTOPRIGHT)]
    [TestCase(0.0, 599.0, ChromedWindow.HTBOTTOMLEFT)]
    [TestCase(2.0, 585.0, ChromedWindow.HTBOTTOMLEFT)]
    [TestCase(799.0, 599.0, ChromedWindow.HTBOTTOMRIGHT)]
    [TestCase(797.0, 585.0, ChromedWindow.HTBOTTOMRIGHT)]
    public void EdgesAndCornersHaveGenerousResizeZones(double x, double y, int expected)
    {
        Assert.That(ChromedWindow.GetResizeHitTest(new Point(x, y), WindowSize, Thickness), Is.EqualTo(expected));
    }

    [TestCase(7.0, 300.0)]
    [TestCase(400.0, 300.0)]
    [TestCase(792.9, 300.0)]
    [TestCase(400.0, 7.0)]
    [TestCase(-1.0, 300.0)]
    [TestCase(800.0, 300.0)]
    public void InteriorAndOutsidePointsAreNotResizeZones(double x, double y)
    {
        Assert.That(ChromedWindow.GetResizeHitTest(new Point(x, y), WindowSize, Thickness), Is.Null);
    }

    [Test]
    public void ZeroThicknessDisablesResizeZones()
    {
        Assert.That(ChromedWindow.GetResizeHitTest(new Point(0, 0), WindowSize, 0), Is.Null);
    }

    [Test]
    public void DefaultResizeBorderIsAtLeastFivePixels()
    {
        Assert.That(ChromedWindow.DefaultResizeBorderThickness, Is.GreaterThanOrEqualTo(5));
    }
}
