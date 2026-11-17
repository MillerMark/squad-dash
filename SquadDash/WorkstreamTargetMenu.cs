using System;
using System.Windows;
using System.Windows.Controls;

namespace SquadDash;

internal static class WorkstreamTargetMenu {
    public static MenuItem Create(WorkstreamCatalogController controller, string? itemId,
        Action<string> beginInlineRename, Action<Exception> reportError) {
        var menu = new MenuItem { Header = "Target workstream" };
        menu.SetResourceReference(FrameworkElement.StyleProperty, "ThemedMenuItemStyle");
        menu.SubmenuOpened += (_, e) => {
            if (!ReferenceEquals(e.OriginalSource, menu))
                return;
            Populate(menu, controller, itemId, beginInlineRename, reportError);
        };
        Populate(menu, controller, itemId, beginInlineRename, reportError);
        return menu;
    }

    private static void Populate(MenuItem menu, WorkstreamCatalogController controller, string? itemId,
        Action<string> beginInlineRename, Action<Exception> reportError) {
        menu.Items.Clear();
        menu.IsEnabled = controller.CanRetarget(itemId);
        var create = new MenuItem { Header = "New workstream\u2026" };
        create.SetResourceReference(FrameworkElement.StyleProperty, "ThemedMenuItemStyle");
        create.Click += (_, _) => Execute(() => {
            var stream = controller.CreateForTarget(itemId);
            beginInlineRename(stream.StableId);
        }, reportError);
        menu.Items.Add(create);
        var separator = new Separator();
        separator.SetResourceReference(FrameworkElement.StyleProperty, "ThemedMenuSeparatorStyle");
        separator.Opacity = 0.5;
        menu.Items.Add(separator);
        var currentTargetId = controller.GetTargetWorkstreamId(itemId);
        foreach (var stream in controller.Workstreams) {
            var target = new MenuItem {
                Header = new TextBlock { Text = stream.DisplayName },
                Tag = stream.StableId,
                IsCheckable = true,
                IsChecked = stream.StableId == currentTargetId
            };
            target.SetResourceReference(FrameworkElement.StyleProperty, "ThemedMenuItemStyle");
            target.Click += (_, _) => Execute(() => controller.Target(itemId, stream.StableId), reportError);
            menu.Items.Add(target);
        }
    }

    private static void Execute(Action command, Action<Exception> reportError) {
        try {
            command();
        }
        catch (ArgumentException ex) {
            reportError(ex);
        }
        catch (InvalidOperationException ex) {
            reportError(ex);
        }
        catch (System.IO.IOException ex) {
            reportError(ex);
        }
        catch (UnauthorizedAccessException ex) {
            reportError(ex);
        }
    }
}
