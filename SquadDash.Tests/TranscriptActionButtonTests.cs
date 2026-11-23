using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class TranscriptActionButtonTests
{
    [TestCase("Dark")]
    [TestCase("Light")]
    public void TranscriptAction_UsesUnderlinedThemeLinkAndMetricsFont_AndRemainsClickable(string theme)
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "SquadDash")))
            directory = directory.Parent;
        var source = Path.Combine(directory?.FullName
            ?? throw new DirectoryNotFoundException("SquadDash source not found."), "SquadDash");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var element = new XElement(XDocument.Load(Path.Combine(source, "App.xaml"))
            .Descendants(presentation + "Style")
            .Single(style => (string?)style.Attribute(x + "Key") == "TranscriptActionButtonStyle"));
        element.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);

        var panel = new StackPanel();
        using var themeStream = File.OpenRead(Path.Combine(source, "Themes", theme + ".xaml"));
        panel.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(themeStream));
        panel.Resources["FontSizeBody"] = 13.0;
        panel.Resources["TranscriptActionButtonStyle"] = (Style)XamlReader.Parse(element.ToString());
        var button = new ClickableButton { Content = "Transcript" };
        button.SetResourceReference(FrameworkElement.StyleProperty, "TranscriptActionButtonStyle");
        panel.Children.Add(button);
        var clicks = 0;
        button.Click += (_, _) => clicks++;

        foreach (var fontSize in new[] { 13.0, 20.0 })
        {
            panel.Resources["FontSizeBody"] = fontSize;
            panel.Measure(new Size(720, 100));
            panel.Arrange(new Rect(panel.DesiredSize));
            panel.UpdateLayout();
            var border = (Border)VisualTreeHelper.GetChild(button, 0);
            var text = (TextBlock)border.Child;
            Assert.Multiple(() =>
            {
                Assert.That(text.Text, Is.EqualTo("Transcript"));
                Assert.That(text.FontSize, Is.EqualTo(fontSize));
                Assert.That(text.Foreground, Is.SameAs(panel.FindResource("DocumentLinkText")));
                Assert.That(text.TextDecorations.Any(decoration =>
                    decoration.Location == TextDecorationLocation.Underline), Is.True);
                Assert.That(button.BorderThickness, Is.EqualTo(new Thickness(0)));
                Assert.That(button.Padding, Is.EqualTo(new Thickness(0)));
                Assert.That(button.Focusable, Is.True);
                Assert.That(button.IsHitTestVisible, Is.True);
            });
            button.PerformClick();
        }

        Assert.That(clicks, Is.EqualTo(2));
    }

    private sealed class ClickableButton : Button
    {
        internal void PerformClick() => OnClick();
    }
}
