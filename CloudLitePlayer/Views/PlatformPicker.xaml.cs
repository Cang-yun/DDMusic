using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

internal partial class PlatformPicker : UserControl
{
    private IEnumerable<CheckBox> Options => Choices.Children.Cast<CheckBox>();
    public string[] SelectedPlatforms => Options.Where(box => box.IsChecked == true).Select(box => (string)box.Tag).ToArray();

    public PlatformPicker(ScriptPlugin plugin)
    {
        InitializeComponent();
        SourceName.Text = plugin.Name;
        foreach (string id in plugin.LxSources ?? [])
        {
            var option = new CheckBox
            {
                Tag = id,
                Content = ScriptRegistry.PlatformName(id),
                IsChecked = plugin.IsPlatformSelected(id)
            };
            option.Click += (_, _) => UpdateSelection();
            Choices.Children.Add(option);
        }
        UpdateSelection();
    }

    public PlayerDialog CreateDialog()
    {
        var dialog = new PlayerDialog("平台管理", 424);
        dialog.SetBody(this);
        Confirm.Click += (_, _) => dialog.DialogResult = true;
        return dialog;
    }

    private void ToggleAll_Click(object sender, RoutedEventArgs e)
    {
        bool select = Options.Any(box => box.IsChecked != true);
        foreach (var box in Options) box.IsChecked = select;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        int count = Options.Count(box => box.IsChecked == true);
        SelectedCount.Text = $"已选 {count} / {Choices.Children.Count}";
        ToggleAll.Content = count == Choices.Children.Count ? "全不选" : "全选";
    }
}
