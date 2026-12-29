using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>The name of the new archive and in which folder it is made.</summary>
internal sealed record PackRequest(string Name, bool ToOther);

/// <summary>
/// Asked before anything is read. ShowDialog&lt;PackRequest?&gt; returns null unless a usable name was accepted.
/// </summary>
internal sealed class PackOptionsWindow : OperationWindow
{
    internal PackOptionsWindow(Selection items, string activeFolder, string otherFolder, bool stacked)
        : base("建立 ZIP")
    {
        AutomationProperties.SetAutomationId(this, "PackOptionsWindow");
        if (items.SaysLeftOut is { } hidden)
            Body.Children.Add(Label("PackHidden", hidden, Palette.Warning, true));
        var name = new TextBox { Text = ZipText.DefaultName(items.Folder, items.Items) };
        AutomationProperties.SetAutomationId(name, "PackName");
        AutomationProperties.SetName(name, "ZIP 名稱");
        Palette.Dress(name, framed: true);
        var problem = Label("PackNameProblem", "", Palette.Warning, true);
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
        var target = new ComboBox
        {
            ItemsSource = new[] { ZipText.Destination(true, stacked, otherFolder), ZipText.Destination(false, stacked, activeFolder) },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, IsTextSearchEnabled = false,
        };
        AutomationProperties.SetAutomationId(target, "PackTarget");
        AutomationProperties.SetName(target, "建立在");
        GuardWheel(target);
        Body.Children.AddRange([
            Label("PackNameLabel", "ZIP 名稱", Palette.Ink, true), name, problem,
            Label("PackTargetLabel", "建立在", Palette.Ink, true), target,
            Label("PackKept", ZipText.Kept, Palette.Quiet)]);
        var proceed = Press("PackContinue", "繼續");
        void Accept()
        {
            var typed = name.Text ?? "";
            if (ZipText.NameProblem(typed) is null) Close(new PackRequest(ZipText.ArchiveName(typed), target.SelectedIndex == 0));
        }
        void Check()
        {
            var why = ZipText.NameProblem(name.Text ?? "");
            problem.Text = why ?? "";
            problem.IsVisible = why is not null;
            proceed.IsEnabled = why is null;
        }
        proceed.Click += (_, _) => Accept();
        name.TextChanged += (_, _) => Check();
        Check();
        var cancel = Press("PackCancel", "取消", () => Close(null));
        cancel.IsCancel = true;
        Actions(cancel, proceed);
        // The name is what is asked, so the keyboard starts there, with the ending left out of the selection.
        Opened += (_, _) =>
        {
            name.Focus();
            name.SelectionStart = 0;
            name.SelectionEnd = Math.Max(0, (name.Text?.Length ?? 0) - ".zip".Length);
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && target.IsDropDownOpen) { target.IsDropDownOpen = false; e.Handled = true; }
            else if (target.IsDropDownOpen) return;
            else if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && name.IsKeyboardFocusWithin) { e.Handled = true; Accept(); }
        }, RoutingStrategies.Tunnel);
    }
}
