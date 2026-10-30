using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SquadDash.GuidedTours;

namespace SquadDash.Tests;

[TestFixture]
[NonParallelizable]
internal sealed class GuidedTourPromptIntelliSenseCommandsTests
{
    [TestCase(true)]
    [TestCase(false)]
    public void ShowSlashIntelliSense_EmptyPrompt_FocusesPromptAndSeedsSlash(bool focusElsewhereFirst)
    {
        WpfTestContext.Run(async () =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText(string.Empty);
            host.Prompt.SetCaretOffset(0);
            if (focusElsewhereFirst)
                host.FocusElsewhere();
            else
                host.FocusPrompt();

            var probe = new CommandProbe(host.Prompt);
            await probe.Registry.ExecuteAsync("ShowSlashIntelliSense");

            Assert.Multiple(() =>
            {
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("/"));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(1));
                Assert.That(probe.LastUpdateText, Is.EqualTo("/"));
                Assert.That(probe.LastUpdateCaret, Is.EqualTo(1));
                Assert.That(probe.KeptOpenTrigger, Is.EqualTo("slash"));
                Assert.That(host.Prompt.IsKeyboardFocusWithin, Is.True);
                var focused = Keyboard.FocusedElement as DependencyObject;
                Assert.That(focused, Is.Not.Null);
                Assert.That(Window.GetWindow(focused!), Is.SameAs(host.Window));
            });
        });
    }

    [Test]
    public void ShowSlashIntelliSense_ExistingSlashAtCaretZero_PreservesTextAndMovesCaretToEnd()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText("/he");
            host.Prompt.SetCaretOffset(0);
            host.FocusElsewhere();

            var probe = new CommandProbe(host.Prompt);
            probe.Registry.Execute("ShowSlashIntelliSense");

            Assert.Multiple(() =>
            {
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("/he"));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(3));
                Assert.That(probe.LastUpdateText, Is.EqualTo("/he"));
                Assert.That(probe.LastUpdateCaret, Is.EqualTo(3));
                Assert.That(probe.KeptOpenTrigger, Is.EqualTo("slash"));
                Assert.That(host.Prompt.IsKeyboardFocusWithin, Is.True);
            });
        });
    }

    [Test]
    public void ShowSlashIntelliSense_RepeatedCommand_IsIdempotent()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText(string.Empty);
            host.Prompt.SetCaretOffset(0);
            host.FocusElsewhere();

            var probe = new CommandProbe(host.Prompt);
            probe.Registry.Execute("ShowSlashIntelliSense");
            probe.Registry.Execute("ShowSlashIntelliSense");

            Assert.Multiple(() =>
            {
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("/"));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(1));
                Assert.That(probe.UpdateCount, Is.EqualTo(2));
                Assert.That(probe.LastUpdateText, Is.EqualTo("/"));
                Assert.That(probe.LastUpdateCaret, Is.EqualTo(1));
                Assert.That(probe.KeptOpenTrigger, Is.EqualTo("slash"));
            });
        });
    }

    [Test]
    public void ShowSlashIntelliSense_NonSlashDraft_DoesNotMutateOrKeepOpen()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText("draft content");
            host.Prompt.SetCaretOffset(0);
            host.FocusElsewhere();

            var probe = new CommandProbe(host.Prompt);
            probe.Registry.Execute("ShowSlashIntelliSense");

            Assert.Multiple(() =>
            {
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("draft content"));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(0));
                Assert.That(probe.UpdateCount, Is.EqualTo(0));
                Assert.That(probe.KeptOpenTrigger, Is.Null);
            });
        });
    }

    [Test]
    public void ShowAtIntelliSense_AppendsAtWhenMissing_AndReachableViaExecuteAsync()
    {
        WpfTestContext.Run(async () =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText("Sim");
            host.Prompt.SetCaretOffset(1);
            host.FocusElsewhere();

            var probe = new CommandProbe(host.Prompt);
            await probe.Registry.ExecuteAsync("ShowAtIntelliSense");

            Assert.Multiple(() =>
            {
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("Sim@"));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(4));
                Assert.That(probe.LastUpdateText, Is.EqualTo("Sim@"));
                Assert.That(probe.LastUpdateCaret, Is.EqualTo(4));
                Assert.That(probe.KeptOpenTrigger, Is.EqualTo("at"));
                Assert.That(host.Prompt.IsKeyboardFocusWithin, Is.True);
            });
        });
    }

    [Test]
    public void ShowAtIntelliSense_AlreadyEndsWithAt_IsIdempotentAndKeepsOpen()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText("Sim@");
            host.Prompt.SetCaretOffset(0);
            host.FocusElsewhere();

            var probe = new CommandProbe(host.Prompt);
            probe.Registry.Execute("ShowAtIntelliSense");

            Assert.Multiple(() =>
            {
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("Sim@"));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(4));
                Assert.That(probe.LastUpdateText, Is.EqualTo("Sim@"));
                Assert.That(probe.LastUpdateCaret, Is.EqualTo(4));
                Assert.That(probe.KeptOpenTrigger, Is.EqualTo("at"));
            });
        });
    }

    [Test]
    public void ShowSlashIntelliSense_BeforeSimulatedTyping_UpdatesPopupAfterFinalCaretRefresh()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            var prompt = host.Prompt;
            host.FocusElsewhere();
            var list = new ListBox();
            var popup = new Popup { PlacementTarget = prompt, Child = list, StaysOpen = true };
            IntelliSenseState? state = null;

            // Use the same activation/update contract as MainWindow, including caret-zero gating.
            void Update(string text, int caret)
            {
                caret = Math.Clamp(caret, 0, text.Length);
                if (state is not null)
                    state = IntelliSenseController.UpdateFromText(state, text, caret);
                else if (caret > 0 && text.StartsWith('/') && !text.Contains(' ') && !text.Contains('\n'))
                {
                    var activated = IntelliSenseController.TryActivate(
                        '/', 0, ["/help", "/clear"], filterIncludesTrigger: true)!;
                    state = IntelliSenseController.UpdateFromText(activated, text, text.Length);
                }
                list.ItemsSource = state?.FilteredSuggestions;
                popup.IsOpen = state is not null;
            }

            var registry = new GuidedTourCommandRegistry();
            GuidedTourPromptIntelliSenseCommands.Register(
                registry, prompt,
                (text, caret, _) =>
                {
                    prompt.SetPlainText(text);
                    prompt.SetCaretOffset(caret);
                },
                Update, _ => { });
            prompt.TextChanged += (_, _) => Update(prompt.GetPlainText(), prompt.GetCaretOffset());

            try
            {
                registry.Execute("ShowSlashIntelliSense");
                Assert.That(popup.IsOpen, Is.True);
                Assert.That(list.Items.Count, Is.EqualTo(2));

                Assert.That(GuidedTourPromptTyping.TryInsertText(prompt, "/", "h"), Is.True);
                Update(prompt.GetPlainText(), prompt.GetCaretOffset());

                Assert.That(popup.IsOpen, Is.True);
                Assert.That(prompt.GetCaretOffset(), Is.EqualTo(2));
                Assert.That(list.Items.Cast<string>(), Is.EqualTo(new[] { "/help" }));
            }
            finally
            {
                popup.IsOpen = false;
            }
        });
    }

    [Test]
    public void ShowSlashIntelliSense_FocusInAnotherAvalonEditWindow_TargetsPromptHost()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            var editor = new ICSharpCode.AvalonEdit.TextEditor { Text = "unrelated editor" };
            var otherWindow = new Window { Content = editor, Width = 300, Height = 150, ShowInTaskbar = false };
            try
            {
                otherWindow.Show();
                otherWindow.Activate();
                Keyboard.Focus(editor.TextArea);
                host.Pump();
                Assert.That(editor.IsKeyboardFocusWithin, Is.True);
                Assert.That(host.Prompt.IsKeyboardFocusWithin, Is.False);

                var probe = new CommandProbe(host.Prompt);
                probe.Registry.Execute("ShowSlashIntelliSense");

                Assert.That(host.Prompt.IsKeyboardFocused, Is.True);
                Assert.That(host.Window.IsActive, Is.True);
                Assert.That(probe.LastUpdateText, Is.EqualTo("/"));
                Assert.That(probe.LastUpdateCaret, Is.EqualTo(1));
                Assert.That(editor.Text, Is.EqualTo("unrelated editor"));
            }
            finally
            {
                otherWindow.Close();
            }
        });
    }

    [Test]
    public void MainWindow_Source_RegistersGuidedTourPromptIntelliSenseHelper()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain("GuidedTourPromptIntelliSenseCommands.Register("));
            Assert.That(source, Does.Not.Contain("_guidedTourCoordinator.CommandRegistry.Register(\"ShowSlashIntelliSense\""));
            Assert.That(source, Does.Not.Contain("_guidedTourCoordinator.CommandRegistry.Register(\"ShowAtIntelliSense\""));
        });
    }

    [Test]
    public void MainWindow_Source_TourTypingTick_RefreshesIntelliSenseAfterInsertionAndSyncBeforeCompletionCommand()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var methodStart = source.IndexOf("private void StartTypeIntoPromptAnimation(", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void OfferGuidedTourOnFirstRun()", methodStart, StringComparison.Ordinal);

        Assert.That(methodStart, Is.GreaterThanOrEqualTo(0));
        Assert.That(methodEnd, Is.GreaterThan(methodStart));

        var method = source[methodStart..methodEnd];
        var restoreIndex = method.IndexOf("ApplyTourTypingText(item, insertionText);", StringComparison.Ordinal);
        var syncIndex = method.IndexOf("SyncQueuePanel();", Math.Max(restoreIndex, 0), StringComparison.Ordinal);
        var refreshIndex = method.IndexOf("TryUpdateIntelliSense();", Math.Max(syncIndex, 0), StringComparison.Ordinal);
        var completionIndex = method.IndexOf(
            "if (stepIndex == steps.Count && !string.IsNullOrWhiteSpace(onCompleteCommand))",
            Math.Max(refreshIndex, 0),
            StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(restoreIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(syncIndex, Is.GreaterThan(restoreIndex));
            Assert.That(refreshIndex, Is.GreaterThan(syncIndex));
            Assert.That(completionIndex, Is.GreaterThan(refreshIndex));
            Assert.That(method, Does.Contain("if (_activeTabId == item.Id)"));
            Assert.That(method, Does.Not.Contain("SetPromptTextBoxLogicalBuffer(item.Text, item.Text.Length, reason: \"tour-type\");"));
        });
    }

    [Test]
    public void TourTyping_PlainText_AppendsWithoutReplacingParagraphs_AndLeavesFinalCaret()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText(string.Empty);
            var paragraph = host.Prompt.Document.Blocks.FirstBlock;
            var expected = string.Empty;
            foreach (var character in "/help\nnext")
            {
                Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, expected, character.ToString()), Is.True);
                expected += character;
                Assert.That(host.Prompt.GetPlainText(), Is.EqualTo(expected));
                Assert.That(host.Prompt.GetCaretOffset(), Is.EqualTo(expected.Length));
                Assert.That(host.Prompt.Document.Blocks.FirstBlock, Is.SameAs(paragraph));
            }
        });
    }

    [Test]
    public void TourTyping_OpenFence_ContinuesInSameRegionWithoutRebuildingPrompt()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.FocusPrompt();
            host.Prompt.SetPlainText(string.Empty);
            var expected = string.Empty;
            foreach (var character in "I saw this while debugging.\n\n```")
            {
                Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, expected, character.ToString()), Is.True);
                expected = host.Prompt.GetPlainText();
                host.Pump();
            }

            var region = RichTextBoxExtensions.EnumerateEmbeddedRegions(host.Prompt).Single();
            var editor = VisualTreeSearch.FindChild<ICSharpCode.AvalonEdit.TextEditor>(region)!;
            var document = editor.Document;
            var blocks = host.Prompt.Document.Blocks.ToArray();
            var hostChanges = 0;
            host.Prompt.TextChanged += (_, _) => hostChanges++;
            var content = string.Empty;
            foreach (var character in "\npublic class Main {\n\n}")
            {
                Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, expected, character.ToString()), Is.True);
                expected = host.Prompt.GetPlainText();
                content += character;
                host.Pump();
                Assert.Multiple(() =>
                {
                    Assert.That(RichTextBoxExtensions.EnumerateEmbeddedRegions(host.Prompt).Single(), Is.SameAs(region));
                    Assert.That(host.Prompt.Document.Blocks.ToArray(), Is.EqualTo(blocks));
                    Assert.That(editor.Document, Is.SameAs(document));
                    Assert.That(region.Content, Is.EqualTo(content));
                    Assert.That(editor.CaretOffset, Is.EqualTo(content.Length));
                    Assert.That(expected, Does.Contain(region.ToFencedText()));
                    Assert.That(hostChanges, Is.Zero, "In-region ticks must not mutate the host document.");
                });
            }
        });
    }

    [Test]
    public void TourTyping_ClosingFence_ContinuesOutsideRegionWithoutReplacingIt()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.FocusPrompt();
            host.Prompt.SetPlainText("```");
            Assert.That(EmbeddedCodeRegionManager.TryConvertOpenFence(host.Prompt), Is.True);
            host.Pump();
            var region = RichTextBoxExtensions.EnumerateEmbeddedRegions(host.Prompt).Single();
            var expected = host.Prompt.GetPlainText();
            foreach (var character in "code\n```")
            {
                Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, expected, character.ToString()), Is.True);
                expected = host.Prompt.GetPlainText();
                host.Pump();
            }
            Assert.That(region.Content, Is.EqualTo("code"));
            Assert.That(region.HasContentKeyboardFocus, Is.False);
            Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, expected, "after"), Is.True);
            Assert.That(region.Content, Is.EqualTo("code"));
            Assert.That(host.Prompt.GetPlainText(), Does.EndWith("after"));
            Assert.That(RichTextBoxExtensions.EnumerateEmbeddedRegions(host.Prompt).Single(), Is.SameAs(region));
        });
    }

    [Test]
    public void TourTyping_ActiveRegionInAnotherPrompt_IsNotModified()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            using var other = new PromptHost();
            other.FocusPrompt();
            other.Prompt.SetPlainText("```");
            Assert.That(EmbeddedCodeRegionManager.TryConvertOpenFence(other.Prompt), Is.True);
            other.Pump();
            var region = RichTextBoxExtensions.EnumerateEmbeddedRegions(other.Prompt).Single();
            host.Prompt.SetPlainText("draft");

            Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, "draft", "!"), Is.True);
            Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("draft!"));
            Assert.That(region.Content, Is.Empty);
        });
    }

    [Test]
    public void TourTyping_DesynchronizedBuffer_RequestsRecoveryWithoutMutatingDocument()
    {
        WpfTestContext.Run(() =>
        {
            using var host = new PromptHost();
            host.Prompt.SetPlainText("changed");
            var paragraph = host.Prompt.Document.Blocks.FirstBlock;
            Assert.That(GuidedTourPromptTyping.TryInsertText(host.Prompt, "expected", "!"), Is.False);
            Assert.That(host.Prompt.GetPlainText(), Is.EqualTo("changed"));
            Assert.That(host.Prompt.Document.Blocks.FirstBlock, Is.SameAs(paragraph));
        });
    }

    [Test]
    public void MainWindow_Source_TourTyping_UsesIncrementalPathWithGuardedRecoveryAndSerializedQueueText()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        var start = source.IndexOf("private void ApplyTourTypingText(", StringComparison.Ordinal);
        var end = source.IndexOf("private static List<TourTypingStep>", start, StringComparison.Ordinal);
        var method = source[start..end];
        Assert.Multiple(() =>
        {
            Assert.That(method, Does.Contain("if (!GuidedTourPromptTyping.TryInsertText(PromptTextBox, item.Text, text))"));
            Assert.That(method, Does.Contain("reason: \"tour-type-recovery\""));
            Assert.That(method, Does.Contain("item.Text = PromptTextBox.GetPlainText();"));
            Assert.That(method, Does.Contain("_suppressPromptUndoCapture = true;"));
            Assert.That(method, Does.Contain("_suppressPromptUndoCapture = previousSuppress;"));
            Assert.That(method, Does.Contain("_promptUndoHistory.RebaseIfCurrentTextDiffers();"));
            Assert.That(method, Does.Contain("QueuePromptDraftStateRefresh();"));
        });
    }

    [Test]
    public void MainWindow_Source_TypeIntoPromptSupportsInlinePauseMarkers()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));

        Assert.Multiple(() =>
        {
            Assert.That(source, Does.Contain("ParseTourTypingSteps"));
            Assert.That(source, Does.Contain("TryParseTourPauseToken"));
            Assert.That(source, Does.Contain("name.Equals(\"pause\", StringComparison.OrdinalIgnoreCase)"));
            Assert.That(source, Does.Contain("name.Equals(\"delay\", StringComparison.OrdinalIgnoreCase)"));
            Assert.That(source, Does.Contain("<pause:1000>"));
        });
    }

    [Test]
    public void MainWindow_Source_TypeIntoPromptDecodesNewlineEscapes()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs"));
        Assert.That(source, Does.Contain("parts[0].Replace(@\"\\r\", \"\\r\").Replace(@\"\\n\", \"\\n\")"));
    }

    [Test]
    public void MainWindow_Source_SelectPromptText_ClearsOverlayBeforePromptSwap()
    {
        var source = File.ReadAllText(FindRepoFile("SquadDash", "MainWindow.xaml.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var commandStart = source.IndexOf("_guidedTourCoordinator.CommandRegistry.RegisterParameterized(\"SelectPromptText\"", StringComparison.Ordinal);
        var commandEnd = source.IndexOf("_guidedTourCoordinator.CommandRegistry.RegisterParameterized(\"AttachText\"", commandStart, StringComparison.Ordinal);

        Assert.That(commandStart, Is.GreaterThanOrEqualTo(0));
        Assert.That(commandEnd, Is.GreaterThan(commandStart));

        var command = source[commandStart..commandEnd];
        var clearIndex = command.IndexOf("PromptTextStyling.ClearOverlayForContentSwap(PromptTextBox);", StringComparison.Ordinal);
        var setIndex = command.IndexOf("SetPromptTextBoxLogicalBuffer(fullText, selStart + selLength, selStart, selLength, \"tour-select-tab\");", StringComparison.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(clearIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(setIndex, Is.GreaterThan(clearIndex));
        });
    }

    private static string FindRepoFile(params string[] pathParts)
    {
        var current = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine([current.FullName, .. pathParts]);
            if (File.Exists(candidate))
                return candidate;
            current = current.Parent;
        }

        throw new FileNotFoundException($"Could not find repository file '{Path.Combine(pathParts)}'.");
    }

    private sealed class PromptHost : IDisposable
    {
        internal PromptHost()
        {
            Prompt = new RichTextBox { Width = 320, Height = 120 };
            Other = new TextBox { Width = 200, Text = "other" };
            var panel = new StackPanel();
            panel.Children.Add(Other);
            panel.Children.Add(Prompt);
            Window = new Window
            {
                Width = 500,
                Height = 300,
                Content = panel,
                ShowInTaskbar = false
            };
            Window.Show();
            Pump();
            Window.UpdateLayout();
        }

        internal Window Window { get; }
        internal RichTextBox Prompt { get; }
        internal TextBox Other { get; }

        internal void FocusElsewhere()
        {
            Other.Focus();
            Keyboard.Focus(Other);
            Pump();
            Assert.That(Other.IsKeyboardFocused, Is.True);
        }

        internal void FocusPrompt()
        {
            Prompt.Focus();
            Keyboard.Focus(Prompt);
            Pump();
            Assert.That(Prompt.IsKeyboardFocused, Is.True);
        }

        internal void Pump() => Window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        public void Dispose()
        {
            foreach (var region in RichTextBoxExtensions.EnumerateEmbeddedRegions(Prompt))
                region.DisposeRegionResources();
            Window.Close();
        }
    }

    private sealed class CommandProbe
    {
        internal CommandProbe(RichTextBox prompt)
        {
            Registry = new GuidedTourCommandRegistry();
            GuidedTourPromptIntelliSenseCommands.Register(
                Registry,
                prompt,
                (text, caret, _) =>
                {
                    prompt.SetPlainText(text);
                    prompt.SetCaretOffset(caret);
                },
                (text, caret) =>
                {
                    Assert.That(prompt.IsKeyboardFocused, Is.True, "Focus must be restored before activation.");
                    LastUpdateText = text;
                    LastUpdateCaret = caret;
                    UpdateCount++;
                },
                trigger => KeptOpenTrigger = trigger);
        }

        internal GuidedTourCommandRegistry Registry { get; }
        internal string? LastUpdateText { get; private set; }
        internal int LastUpdateCaret { get; private set; }
        internal int UpdateCount { get; private set; }
        internal string? KeptOpenTrigger { get; private set; }
    }
}
