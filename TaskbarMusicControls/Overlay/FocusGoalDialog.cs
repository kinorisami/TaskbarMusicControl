using System.Windows;
using System.Windows.Controls;

namespace TaskbarMusicControls.Overlay;

internal sealed class FocusGoalDialog : Window
{
    private readonly TextBox _goalBox;

    public string Goal => _goalBox.Text;
    public string InitialGoal { get; set; } = "";

    public FocusGoalDialog()
    {
        Title = "Add focus goal";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = System.Windows.Media.Brushes.White;

        _goalBox = new TextBox
        {
            Margin = new Thickness(0, 8, 0, 12),
            MinWidth = 290,
            MaxLength = 200,
            Padding = new Thickness(7, 5, 7, 5),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _goalBox.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                DialogResult = true;
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Escape)
            {
                DialogResult = false;
                e.Handled = true;
            }
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancel = new Button
        {
            Content = "Cancel",
            MinWidth = 72,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var add = new Button { Content = "Add", MinWidth = 72, IsDefault = true };
        add.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(add);

        var content = new StackPanel { Margin = new Thickness(16) };
        content.Children.Add(new TextBlock
        {
            Text = "What do you want to focus on?",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold
        });
        content.Children.Add(_goalBox);
        content.Children.Add(buttons);
        Content = content;
        Loaded += (_, _) =>
        {
            _goalBox.Text = InitialGoal;
            _goalBox.Focus();
            _goalBox.SelectAll();
        };
    }
}
