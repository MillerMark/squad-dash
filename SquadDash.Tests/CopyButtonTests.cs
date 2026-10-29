using System.Threading;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
public class CopyButtonTests
{
    [Test]
    public void ExplicitStyleReplacement_StillConstrainsIconToLiveFontSize()
    {
        var button = new CopyButton
        {
            Resources = CreateResources(
                new Viewbox { Child = new Border { Width = 100, Height = 120 } },
                new Viewbox { Child = new Border { Width = 80, Height = 80 } }),
            // Reproduces chromed windows that intentionally replace the implicit
            // CopyButton style with ThemedButtonStyle or QuickReplyButtonStyle.
            Style = new Style(typeof(Button)),
            FontSize = 18,
            CopyTooltip = "Copy test content",
        };
        var icon = (FrameworkElement)button.Content;

        Assert.Multiple(() =>
        {
            Assert.That(BindingOperations.GetBinding(icon, FrameworkElement.WidthProperty), Is.Not.Null);
            Assert.That(BindingOperations.GetBinding(icon, FrameworkElement.HeightProperty), Is.Not.Null);
            Assert.That(icon.Width, Is.EqualTo(18));
            Assert.That(icon.Height, Is.EqualTo(18));
        });

        button.FontSize = 24;

        Assert.Multiple(() =>
        {
            Assert.That(icon.Width, Is.EqualTo(24));
            Assert.That(icon.Height, Is.EqualTo(24));
        });
    }

    [Test]
    public void ClickThenDismissFeedback_ChangesToCopiedIconAndRestoresCopyIcon()
    {
        var button = new TestCopyButton
        {
            Resources = CreateResources(
                new Viewbox { Tag = "copy" },
                new Viewbox { Tag = "copied" }),
            CopyTooltip = "Copy test content",
            CopyAction = () => Task.FromResult(ClipboardWriteResult.Success()),
        };

        button.InvokeClick();

        Assert.Multiple(() =>
        {
            Assert.That(button.IsCopied, Is.True);
            Assert.That(button.IsCopyFailed, Is.False);
            Assert.That(button.ToolTip, Is.EqualTo("Copied."));
            Assert.That(((FrameworkElement)button.Content).Tag, Is.EqualTo("copied"));
        });

        button.DismissFeedback();

        Assert.Multiple(() =>
        {
            Assert.That(button.IsCopied, Is.False);
            Assert.That(((FrameworkElement)button.Content).Tag, Is.EqualTo("copy"));
        });
    }

    [Test]
    public void FailedCopy_ShowsRedXAndBoldErrorInPopupAndTooltip_ThenResets()
    {
        var button = new TestCopyButton
        {
            CopyTooltip = "Copy content",
            CopyAction = () => Task.FromResult(ClipboardWriteResult.Failure("Clipboard is busy.")),
            Resources = CreateResources(new Viewbox { Tag = "copy" }, new Viewbox { Tag = "copied" })
        };
        var host = new Window { Content = button, ShowActivated = false, ShowInTaskbar = false };
        host.Resources["AbortButtonText"] = Brushes.Red;
        try
        {
            host.Show();
            button.InvokeClick();
            var popup = (Popup)typeof(CopyButton).GetField("_copiedPopup",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(button)!;
            var popupText = (TextBlock)((Border)popup.Child).Child;
            var hint = (TextBlock)button.ToolTip;
            // Put the tooltip in its ordinary WPF presentation tree.
            var tooltip = new ToolTip { Content = hint, PlacementTarget = button, IsOpen = true };
            try
            {
                Assert.Multiple(() =>
                {
                    Assert.That(button.IsCopied, Is.False);
                    Assert.That(button.IsCopyFailed, Is.True);
                    Assert.That(((TextBlock)button.Content).Text, Is.EqualTo("X"));
                    Assert.That(((TextBlock)button.Content).Foreground, Is.EqualTo(Brushes.Red));
                    Assert.That(popupText.Text, Is.EqualTo("Clipboard is busy."));
                    Assert.That(popupText.FontWeight, Is.EqualTo(FontWeights.Bold));
                    Assert.That(popupText.Foreground, Is.EqualTo(Brushes.Red));
                    Assert.That(hint.Text, Is.EqualTo(popupText.Text));
                    Assert.That(hint.FontWeight, Is.EqualTo(FontWeights.Bold));
                    Assert.That(hint.Foreground, Is.EqualTo(Brushes.Red));
                });
            }
            finally { tooltip.IsOpen = false; }
            button.DismissFeedback();
            Assert.Multiple(() =>
            {
                Assert.That(button.IsCopyFailed, Is.False);
                Assert.That(button.IsCopied, Is.False);
                Assert.That(button.ToolTip, Is.EqualTo("Copy content"));
                Assert.That(((FrameworkElement)button.Content).Tag, Is.EqualTo("copy"));
                Assert.That(popup.IsOpen, Is.False);
            });
        }
        finally { host.Close(); }
    }

    [Test]
    public void MissingOperation_AndEmptyText_NeverClaimSuccess()
    {
        var button = new TestCopyButton();
        button.InvokeClick();
        Assert.That(button.IsCopyFailed, Is.True);
        Assert.That(button.IsCopied, Is.False);
        button.CopyTextProvider = () => "";
        button.InvokeClick();
        Assert.That(button.IsCopied, Is.False);
        Assert.That(((TextBlock)button.ToolTip).Text, Does.Contain("no text"));
        button.DismissFeedback();
    }

    [Test]
    public void ClipboardException_ClearsPreviousSuccessAndExposesReason()
    {
        var button = new TestCopyButton { CopyAction = () => Task.FromResult(ClipboardWriteResult.Success()) };
        button.InvokeClick();
        Assert.That(button.IsCopied, Is.True);
        button.CopyAction = () => throw new ExternalException("Access denied.");
        button.InvokeClick();
        Assert.Multiple(() =>
        {
            Assert.That(button.IsCopied, Is.False);
            Assert.That(button.IsCopyFailed, Is.True);
            Assert.That(((TextBlock)button.ToolTip).Text, Does.Contain("Access denied."));
        });
        button.DismissFeedback();
    }

    [Test]
    public void PendingCopy_DoesNotClaimSuccess_AndDismissalPreventsLatePopup()
    {
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            var completion = new TaskCompletionSource<ClipboardWriteResult>();
            var button = new TestCopyButton { CopyAction = () => completion.Task };
            var operation = button.PerformCopyAsync();
            Assert.That(button.IsCopied, Is.False);
            Assert.That(button.IsCopyFailed, Is.False);
            button.DismissFeedback();
            completion.SetResult(ClipboardWriteResult.Success());
            while (!operation.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            Assert.That(operation.GetAwaiter().GetResult().Succeeded, Is.True);
            Assert.That(button.IsCopied, Is.False);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void FeedbackTimer_RestoresCopyIconForBothResults(bool succeeded)
    {
        var button = new TestCopyButton
        {
            FeedbackDuration = TimeSpan.FromMilliseconds(20),
            CopyAction = () => Task.FromResult(succeeded
                ? ClipboardWriteResult.Success()
                : ClipboardWriteResult.Failure("Clipboard unavailable.")),
            Resources = CreateResources(new Viewbox { Tag = "copy" }, new Viewbox { Tag = "copied" })
        };
        try
        {
            button.InvokeClick();
            Assert.That(button.IsCopied || button.IsCopyFailed, Is.True);
            var elapsed = Stopwatch.StartNew();
            while ((button.IsCopied || button.IsCopyFailed) && elapsed.Elapsed < TimeSpan.FromSeconds(2))
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            Assert.That(button.IsCopied || button.IsCopyFailed, Is.False);
            Assert.That(((FrameworkElement)button.Content).Tag, Is.EqualTo("copy"));
        }
        finally { button.DismissFeedback(); }
    }

    [TestCase("Dark")]
    [TestCase("Light")]
    public void FailureIcon_UsesRealXamlAndStopButtonThemeColor(string theme)
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SquadDash", "Themes", "CopyIcons.xaml")))
            root = root.Parent;
        Assert.That(root, Is.Not.Null);
        var themes = Path.Combine(root!.FullName, "SquadDash", "Themes");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var element = XDocument.Load(Path.Combine(themes, "CopyIcons.xaml")).Root!.Elements()
            .Single(e => (string?)e.Attribute(x + "Key") == "CopyFailedFeedback");
        Assert.That((string?)element.Attribute(x + "Shared"), Is.EqualTo("False"));
        element.Attribute(x + "Key")!.Remove();
        element.Attribute(x + "Shared")!.Remove();
        var icon = (Viewbox)XamlReader.Parse(element.ToString());
        var button = new TestCopyButton
        {
            CopyAction = () => Task.FromResult(ClipboardWriteResult.Failure("Clipboard unavailable."))
        };
        button.Resources["CopyFailedFeedback"] = icon;
        var host = new Window { Content = button, ShowActivated = false, ShowInTaskbar = false };
        using var stream = File.OpenRead(Path.Combine(themes, theme + ".xaml"));
        host.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(stream));
        try
        {
            host.Show();
            button.InvokeClick();
            var path = ((Canvas)icon.Child).Children.OfType<System.Windows.Shapes.Path>().Single();
            var geometry = PathGeometry.CreateFromGeometry(path.Data);
            Assert.Multiple(() =>
            {
                Assert.That(button.Content, Is.SameAs(icon));
                Assert.That(button.IsCopied, Is.False);
                Assert.That(path.Stroke, Is.EqualTo(host.FindResource("AbortButtonText")));
                Assert.That(geometry.Figures, Has.Count.EqualTo(2));
                Assert.That(geometry.Figures[0].StartPoint, Is.EqualTo(new Point(5, 5)));
                Assert.That(geometry.Figures[1].StartPoint, Is.EqualTo(new Point(19, 5)));
            });
        }
        finally { host.Close(); }
    }

    private static ResourceDictionary CreateResources(object copyIcon, object copiedIcon)
    {
        return new ResourceDictionary
        {
            ["FontSizeNormal"] = 14.0,
            ["CopyButton"] = copyIcon,
            ["CopiedFeedback"] = copiedIcon,
        };
    }

    private sealed class TestCopyButton : CopyButton
    {
        internal void InvokeClick() => OnClick();
    }
}
