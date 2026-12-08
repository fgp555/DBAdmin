using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DBAdmin;

internal static class WorkspaceDialogs
{
    public static MessageBoxResult ShowMessage(Window owner, string text, string title,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxResult defaultResult = MessageBoxResult.OK)
    {
        var window = Create(owner, title);
        window.ResizeMode = ResizeMode.NoResize;
        window.MinHeight = 0;
        window.SizeToContent = SizeToContent.Height;
        var layout = new DockPanel { Margin = new Thickness(16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        layout.Children.Add(new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) }
        });
        window.Content = layout;

        var result = buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK
        };
        void AddAction(string label, MessageBoxResult answer, bool isCancel = false)
        {
            var button = new Button
            {
                Content = label, Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 72, IsDefault = answer == defaultResult, IsCancel = isCancel
            };
            button.Click += (_, _) => { result = answer; window.Close(); };
            actions.Children.Add(button);
            if (button.IsDefault)
                window.Loaded += (_, _) => button.Focus();
        }

        if (buttons == MessageBoxButton.OK)
            AddAction("OK", MessageBoxResult.OK, isCancel: true);
        else
        {
            AddAction("Yes", MessageBoxResult.Yes);
            AddAction("No", MessageBoxResult.No, isCancel: buttons == MessageBoxButton.YesNo);
            if (buttons == MessageBoxButton.YesNoCancel)
                AddAction("Cancel", MessageBoxResult.Cancel, isCancel: true);
        }
        window.ShowDialog();
        return result;
    }

    public static (int Connection, string Database)? ImportSql(Window owner, string file,
        IReadOnlyList<string> connections, int selected, string suggestion)
    {
        var window = Create(owner, "Import SQL file");
        window.Height = 320;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = System.IO.Path.GetFileName(file), ToolTip = file, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var picker = new ComboBox { ItemsSource = connections, SelectedIndex = selected, Margin = new Thickness(0, 0, 0, 10) };
        var name = new TextBox { Text = suggestion };
        panel.Children.Add(new Label { Content = "Destination connection", Target = picker, Foreground = window.Foreground, Padding = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(picker);
        panel.Children.Add(new Label { Content = "New database name", Target = name, Foreground = window.Foreground, Padding = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(name);
        var hint = new TextBlock
        {
            Text = "Use a trusted backup. An interrupted import may leave partial data.",
            Margin = new Thickness(0, 8, 0, 12), TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(hint);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var accept = new Button { Content = "Import", IsDefault = true, Style = (Style)owner.FindResource("WpfUi.PrimaryButton") };
        accept.Click += (_, _) =>
        {
            if (!SqlDumpImport.IsValidName(name.Text.Trim()))
            {
                hint.Text = "Use 1 to 64 letters without accents, digits, or underscores.";
                name.Focus();
                return;
            }
            window.DialogResult = true;
        };
        actions.Children.Add(accept);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) });
        panel.Children.Add(actions);
        window.Content = panel;
        window.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        return window.ShowDialog() == true ? (picker.SelectedIndex, name.Text.Trim()) : null;
    }

    public static string?[]? Ask(Window owner, string title, params string[] labels) =>
        AskCore(owner, title, labels);

    public static string? AskForName(Window owner, string title, string warning, string name) =>
        AskCore(owner, title, ["Enter or paste the name to confirm."], warning, name)?[0];

    private static string?[]? AskCore(Window owner, string title, string[] labels, string? warning = null, string? name = null)
    {
        var window = Create(owner, title);
        var layout = new DockPanel { Margin = new Thickness(14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var accept = new Button { Content = "OK", IsDefault = true, Padding = new Thickness(12, 6, 12, 6) };
        actions.Children.Add(accept);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = accept.Padding });
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);

        var fields = new StackPanel();
        var inputs = new List<TextBox>();
        if (name is not null)
        {
            fields.Children.Add(new TextBlock
            {
                Text = warning, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            });
            var nameRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var copy = new Button { Content = "Copy name", Margin = new Thickness(8, 0, 0, 0) };
            copy.Click += (_, _) =>
            {
                try
                {
                    Clipboard.SetText(name);
                    inputs[0].Focus();
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    WorkspaceDialogs.ShowMessage(window, "Could not copy to the clipboard.", "Copy name", MessageBoxButton.OK);
                }
            };
            DockPanel.SetDock(copy, Dock.Right);
            nameRow.Children.Add(copy);
            var displayedName = new TextBox { Text = name, IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(displayedName, "Required name");
            nameRow.Children.Add(displayedName);
            fields.Children.Add(nameRow);
        }
        foreach (var label in labels)
        {
            var box = new TextBox { Margin = new Thickness(0, 2, 0, 8), Padding = new Thickness(6), MinWidth = 260 };
            fields.Children.Add(new Label { Content = label, Target = box, Foreground = window.Foreground, Padding = new Thickness(0) });
            fields.Children.Add(box);
            inputs.Add(box);
        }

        if (name is null)
        {
            accept.Click += (_, _) => window.DialogResult = true;
        }
        else
        {
            var input = inputs[0];
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            error.SetResourceReference(TextBlock.ForegroundProperty, "WpfUi.ErrorText");
            System.Windows.Automation.AutomationProperties.SetLiveSetting(error, System.Windows.Automation.AutomationLiveSetting.Polite);
            fields.Children.Add(error);
            accept.Click += (_, _) =>
            {
                if (string.Equals(input.Text, name, StringComparison.Ordinal))
                {
                    window.DialogResult = true;
                    return;
                }

                error.Text = string.IsNullOrWhiteSpace(input.Text)
                    ? "Enter or paste the name to continue."
                    : "The name does not match. Copy the name above and try again.";
                error.Visibility = Visibility.Visible;
                input.Focus();
                input.SelectAll();
            };
            input.TextChanged += (_, _) => error.Visibility = Visibility.Collapsed;
        }

        layout.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = layout;
        window.Loaded += (_, _) => inputs.FirstOrDefault()?.Focus();
        return window.ShowDialog() == true ? inputs.Select(box => (string?)box.Text).ToArray() : null;
    }

    public static void ShowText(Window owner, string title, string content)
    {
        var window = Create(owner, title);
        window.Width = 740;
        window.Height = 490;
        var panel = new DockPanel { Margin = new Thickness(12) };
        var copy = new Button { Content = "Copy", Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 8) };
        copy.Click += (_, _) => { try { Clipboard.SetText(content); } catch (System.Runtime.InteropServices.ExternalException) { } };
        DockPanel.SetDock(copy, Dock.Top);
        panel.Children.Add(copy);
        panel.Children.Add(new TextBox
        {
            Text = content, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = (Brush)owner.FindResource("WpfUi.Workspace"),
            FontFamily = new FontFamily("Consolas"), Padding = new Thickness(8)
        });
        window.Content = panel;
        window.ShowDialog();
    }

    private static Window Create(Window owner, string title)
    {
        var window = new Window
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, Title = title,
            Width = 470, Height = 350, MinWidth = 350, MinHeight = 225, ShowInTaskbar = false,
            Style = (Style)owner.FindResource("WpfUi.DialogWindow")
        };
        window.CommandBindings.Add(new System.Windows.Input.CommandBinding(SystemCommands.CloseWindowCommand,
            (_, _) => window.Close()));
        return window;
    }
}
