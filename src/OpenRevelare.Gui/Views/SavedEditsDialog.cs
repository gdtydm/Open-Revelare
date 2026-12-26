using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;

namespace OpenRevelare.Gui.Views;

internal sealed class SavedEditsDialog : Window
{
    internal enum Operation { Save, Apply, Delete }
    internal sealed record Row(string Name, string Detail, bool CanDelete, bool CanApply = true);
    internal sealed record Choice(Operation Operation, int Index);

    internal SavedEditsDialog(string title, string description, string empty, IReadOnlyList<Row> rows,
        string saveLabel, string applyLabel)
    {
        Title = title;
        Width = 540;
        Height = 420;
        MinWidth = 380;
        MinHeight = 270;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var close = new Button { Content = Loc.T("关闭"), IsCancel = true };
        var save = new Button { Content = saveLabel };
        var apply = new Button { Content = applyLabel, Classes = { "primary" }, IsEnabled = false };
        var delete = new Button { Content = Loc.T("删除"), IsEnabled = false };
        close.Click += (_, _) => Close();
        save.Click += (_, _) => Close(new Choice(Operation.Save, -1));

        var list = new ListBox
        {
            ItemsSource = rows,
            ItemTemplate = new FuncDataTemplate<Row>((row, _) => new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = row!.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = row.Detail, Classes = { "dialogNote" } },
                },
            }),
        };
        list.SelectionChanged += (_, _) =>
        {
            var selected = list.SelectedItem as Row;
            apply.IsEnabled = selected?.CanApply == true;
            delete.IsEnabled = selected?.CanDelete == true;
        };
        apply.Click += (_, _) => Close(new Choice(Operation.Apply, list.SelectedIndex));
        delete.Click += (_, _) => Close(new Choice(Operation.Delete, list.SelectedIndex));

        var footer = DialogLayout.Actions(close, delete, save, apply);
        footer.Margin = new Thickness(0, 12, 0, 0);
        var hint = new TextBlock { Text = description, Classes = { "dialogNote" },
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        var body = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(hint);
        body.Children.Add(footer);
        Control content = rows.Count > 0 ? list : new TextBlock
        {
            Text = empty, Classes = { "dialogNote" }, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        body.Children.Add(content);
        Content = body;
    }
}
