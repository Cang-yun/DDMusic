using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CloudLitePlayer.Views;

internal partial class PlayerDialog : Window
{
    public PlayerDialog(string title, double width, double? height = null)
    {
        InitializeComponent();
        Title = title;
        // Preserve the space allocated to each existing dialog body, including the fixed-size pickers.
        const double previousInset = 8 + 20, previousHeader = 32;
        var margin = DialogCard.Margin;
        var padding = DialogFrame.Padding;
        Width = width + margin.Left + margin.Right + padding.Left + padding.Right - 2 * previousInset;
        if (height is { } fixedHeight)
            Height = fixedHeight + margin.Top + margin.Bottom + padding.Top + padding.Bottom
                - 2 * previousInset + CloseButton.Height - previousHeader;
        else SizeToContent = SizeToContent.Height;
        Loaded += (_, _) =>
        {
            _scrim = Owner switch
            {
                MainWindow player => player.DialogScrim,
                PlayerDialog dialog => dialog.DialogScrim,
                _ => null
            };
            MainWindow.AnimateModal(DialogRoot, DialogCard, DialogTranslate, opening: true, scrim: _scrim);
        };
    }

    private Border? _scrim;
    private bool _closing;
    private bool _finishClose;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _finishClose || !IsLoaded || !IsVisible || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        DialogRoot.IsHitTestVisible = false;
        // WPF clears DialogResult when closing is deferred, so restore the original choice after the fade.
        bool? result = DialogResult;
        MainWindow.AnimateModal(DialogRoot, DialogCard, DialogTranslate, opening: false, () =>
        {
            _finishClose = true;
            if (result.HasValue && DialogResult != result) DialogResult = result;
            else Close();
        }, _scrim);
    }

    protected override void OnClosed(EventArgs e)
    {
        DialogRoot.BeginAnimation(OpacityProperty, null);
        DialogGlass.Disconnect();
        if (_scrim != null)
        {
            _scrim.Visibility = Visibility.Collapsed;
            _scrim.BeginAnimation(OpacityProperty, null);
            _scrim = null;
        }
        base.OnClosed(e);
    }

    public void SetBody(UIElement body) => BodyHost.Content = body;

    public ListBox DetailList() => new()
    {
        Style = (Style)FindResource("DetailListStyle"),
        ItemTemplate = (DataTemplate)FindResource("DetailRowTemplate")
    };

    public static Button Action(string text, bool primary = false)
    {
        var button = new Button { Content = text, MinWidth = 72 };
        if (primary) button.SetResourceReference(StyleProperty, "DialogPrimaryAction");
        return button;
    }

    public static string? Prompt(Window owner, string title, string label, string initial, string submit = "确定",
        int maxLength = 512, (string Label, System.Action Run)? alternate = null)
    {
        var dialog = new PlayerDialog(title, 480) { Owner = owner };
        var input = new TextBox { Text = initial, MaxLength = maxLength, Margin = new Thickness(0, 6, 0, 16) };
        var ok = Action(submit, primary: true);
        ok.IsDefault = true;
        ok.IsEnabled = !string.IsNullOrWhiteSpace(initial);
        input.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        var footer = Footer(ok);
        if (alternate is { } action)
        {
            var button = Action(action.Label);
            button.Margin = new Thickness(0, 0, 8, 0);
            button.Click += (_, _) =>
            {
                dialog.DialogResult = false;
                action.Run();
            };
            footer.Children.Insert(0, button);
        }
        dialog.SetBody(new StackPanel { Children = { new TextBlock { Text = label }, input, footer } });
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    public static bool Confirm(Window owner, string title, string message, string submit)
    {
        var dialog = new PlayerDialog(title, 406) { Owner = owner };
        var ok = Action(submit, primary: true);
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.SetBody(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) },
                Footer(ok)
            }
        });
        return dialog.ShowDialog() == true;
    }

    private static StackPanel Footer(Button confirm)
    {
        var cancel = Action("取消");
        cancel.IsCancel = true;
        cancel.Margin = new Thickness(0, 0, 8, 0);
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, confirm }
        };
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_closing) e.Handled = true;
        else if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        base.OnPreviewKeyDown(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
