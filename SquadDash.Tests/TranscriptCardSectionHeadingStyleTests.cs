using System.Threading;
using System.Windows;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class TranscriptCardSectionHeadingStyleTests
{
    [Test]
    public void Heading_UsesOneTranscriptScaledResourceSet()
    {
        var application = Application.Current ?? new Application();
        var resources = application.Resources;
        var keys = new[]
        {
            TranscriptCardSectionHeadingStyle.FontScaleResourceKey,
            TranscriptCardSectionHeadingStyle.EstimatedLineHeightScaleResourceKey,
            TranscriptCardSectionHeadingStyle.OpacityResourceKey,
            TranscriptCardSectionHeadingStyle.BottomSpacingResourceKey,
            TranscriptCardSectionHeadingStyle.FontSizeResourceKey,
            TranscriptCardSectionHeadingStyle.MarginResourceKey,
            TranscriptCardSectionHeadingStyle.InsetMarginResourceKey,
            TranscriptCardSectionHeadingStyle.CollapsibleFontSizeResourceKey,
            TranscriptCardSectionHeadingStyle.CollapsibleMarginResourceKey,
        };
        var priorValues = keys.ToDictionary(
            key => key,
            key => resources.Contains(key) ? resources[key] : DependencyProperty.UnsetValue);

        try
        {
            resources[TranscriptCardSectionHeadingStyle.FontScaleResourceKey] = 1.2d;
            resources[TranscriptCardSectionHeadingStyle.EstimatedLineHeightScaleResourceKey] = 1.2d;
            resources[TranscriptCardSectionHeadingStyle.OpacityResourceKey] = 0.8d;
            resources[TranscriptCardSectionHeadingStyle.BottomSpacingResourceKey] = 3d;
            TranscriptCardSectionHeadingStyle.UpdateTranscriptScaledResources(resources, 15);

            var heading = TranscriptCardSectionHeadingStyle.Create("What happened", 15);
            var insetHeading = TranscriptCardSectionHeadingStyle.Create(
                "Verify the Following:",
                15,
                includeTopSpacing: false);
            var collapsibleHeading = TranscriptCardSectionHeadingStyle.CreateCollapsible(
                "Technical details",
                15);

            Assert.Multiple(() =>
            {
                Assert.That(heading.FontSize, Is.EqualTo(18).Within(0.001));
                Assert.That(heading.Opacity, Is.EqualTo(0.8));
                Assert.That(heading.Margin.Top, Is.EqualTo(10.8).Within(0.001));
                Assert.That(heading.Margin.Bottom, Is.EqualTo(3));
                Assert.That(heading.Margin.Left, Is.Zero);
                Assert.That(heading.Margin.Right, Is.Zero);
                Assert.That(insetHeading.Margin, Is.EqualTo(new Thickness(0, 0, 0, 3)));
                Assert.That(collapsibleHeading.FontSize, Is.EqualTo(15));
                Assert.That(collapsibleHeading.Opacity, Is.EqualTo(1));
                Assert.That(collapsibleHeading.Margin.Top, Is.EqualTo(5.4).Within(0.001));
                Assert.That(collapsibleHeading.Margin.Bottom, Is.EqualTo(3));
            });

            TranscriptCardSectionHeadingStyle.UpdateTranscriptScaledResources(resources, 20);
            Assert.Multiple(() =>
            {
                Assert.That(
                    resources[TranscriptCardSectionHeadingStyle.FontSizeResourceKey],
                    Is.EqualTo(24),
                    "The effective heading resource should track transcript font changes.");
                Assert.That(
                    resources[TranscriptCardSectionHeadingStyle.CollapsibleFontSizeResourceKey],
                    Is.EqualTo(20),
                    "Collapsible headings should remain at the regular transcript font size.");
                Assert.That(
                    heading.ReadLocalValue(System.Windows.Controls.TextBlock.FontSizeProperty),
                    Is.Not.EqualTo(DependencyProperty.UnsetValue),
                    "Transcript headings should retain a dynamic resource reference.");
            });
        }
        finally
        {
            foreach (var (key, value) in priorValues)
            {
                if (ReferenceEquals(value, DependencyProperty.UnsetValue))
                    resources.Remove(key);
                else
                    resources[key] = value;
            }
        }
    }

    [Test]
    public void NonTranscriptCardHeading_UsesSameResourceControlledScale()
    {
        var application = Application.Current ?? new Application();
        var resources = application.Resources;
        var key = TranscriptCardSectionHeadingStyle.FontScaleResourceKey;
        var priorValue = resources.Contains(key) ? resources[key] : DependencyProperty.UnsetValue;

        try
        {
            resources[key] = 1.2d;

            var heading = TranscriptCardSectionHeadingStyle.CreateForBodyFontSize(
                "Technical details",
                12);

            Assert.Multiple(() =>
            {
                Assert.That(heading.FontSize, Is.EqualTo(14.4).Within(0.001));
                Assert.That(heading.FontWeight, Is.EqualTo(FontWeights.SemiBold));
            });
        }
        finally
        {
            if (ReferenceEquals(priorValue, DependencyProperty.UnsetValue))
                resources.Remove(key);
            else
                resources[key] = priorValue;
        }
    }
}
