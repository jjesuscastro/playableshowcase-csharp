using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace PlayableRecorder;

internal sealed class TaskRangeDialog : Window
{
    private readonly TextBox _selection = CreateRangeTextBox("1-100");
    private readonly TextBlock _summary = new()
    {
        FontSize = 12,
        Foreground = new SolidColorBrush(Color.FromRgb(146, 153, 170)),
        Margin = new Thickness(0, 8, 0, 0)
    };

    public IReadOnlyList<int> SelectedTasks { get; private set; } = [];

    public TaskRangeDialog()
    {
        Title = "Import task HTMLs";
        Width = 500;
        MinWidth = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 38,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
        Background = new SolidColorBrush(Color.FromRgb(12, 14, 19));
        Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247));
        FontFamily = new FontFamily("Segoe UI");
        Content = BuildContent();
        Loaded += (_, _) =>
        {
            UpdateSummary();
            _selection.Focus();
            _selection.SelectAll();
        };
        _selection.TextChanged += (_, _) => UpdateSummary();
    }

    private static TextBox CreateRangeTextBox(string value) => new()
    {
        Text = value,
        Height = 118,
        Padding = new Thickness(10, 7, 10, 7),
        Background = new SolidColorBrush(Color.FromRgb(17, 20, 28)),
        Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(52, 57, 71)),
        BorderThickness = new Thickness(1),
        FontSize = 13,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top
    };

    private UIElement BuildContent()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleBar = new Grid { Background = new SolidColorBrush(Color.FromRgb(16, 19, 26)) };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.png");
        if (File.Exists(iconPath))
            titleContent.Children.Add(new Image
            {
                Source = new BitmapImage(new Uri(iconPath)),
                Width = 16,
                Height = 16
            });
        titleContent.Children.Add(new TextBlock
        {
            Text = "Playable Showcase",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(232, 234, 240)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        });
        titleContent.Children.Add(new TextBlock
        {
            Text = "· Import task range",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(146, 153, 170)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        });
        titleBar.Children.Add(titleContent);

        var closeButton = new Button
        {
            Content = "×",
            Style = (Style)Application.Current.FindResource("WindowCloseButtonStyle"),
            ToolTip = "Close"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeButton, true);
        closeButton.Click += (_, _) => Close();
        Grid.SetColumn(closeButton, 1);
        titleBar.Children.Add(closeButton);
        root.Children.Add(titleBar);

        var layout = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new StackPanel();
        heading.Children.Add(new TextBlock
        {
            Text = "Paste task numbers from a spreadsheet, one per row, or enter ranges such as 60-71. You can mix them too.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(211, 214, 223)),
            Margin = new Thickness(0, 0, 0, 16)
        });
        layout.Children.Add(heading);

        var fields = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
        fields.Children.Add(CreateLabeledField("TASKS", _selection));
        fields.Children.Add(_summary);
        Grid.SetRow(fields, 1);
        layout.Children.Add(fields);

        var buttons = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var cancelButton = new Button
        {
            Content = "Cancel",
            MinWidth = 82,
            Height = 36,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        Grid.SetColumn(cancelButton, 1);
        buttons.Children.Add(cancelButton);
        var importButton = new Button
        {
            Content = "Import tasks",
            MinWidth = 112,
            Height = 36,
            IsDefault = true,
            Background = new SolidColorBrush(Color.FromRgb(128, 104, 248)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(128, 104, 248))
        };
        importButton.Click += (_, _) => Accept();
        Grid.SetColumn(importButton, 2);
        buttons.Children.Add(importButton);
        Grid.SetRow(buttons, 2);
        layout.Children.Add(buttons);

        Grid.SetRow(layout, 1);
        root.Children.Add(layout);
        return root;
    }

    private static StackPanel CreateLabeledField(string label, TextBox textBox)
    {
        var field = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        field.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(146, 153, 170))
        });
        textBox.Margin = new Thickness(0, 6, 0, 0);
        field.Children.Add(textBox);
        return field;
    }

    private void Accept()
    {
        if (!TryParseSelection(_selection.Text, out var tasks, out var error))
        {
            MessageBox.Show(this, error, "Invalid task selection",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SelectedTasks = tasks;
        DialogResult = true;
    }

    private void UpdateSummary()
    {
        if (!TryParseSelection(_selection.Text, out var tasks, out _))
        {
            _summary.Text = "Paste one positive task number per row, or enter ranges such as 60-71.";
            _summary.Foreground = new SolidColorBrush(Color.FromRgb(224, 165, 104));
            return;
        }

        var archives = tasks.Select(task => (task - 1) / 100 + 1).Distinct().Count();
        _summary.Text = $"{tasks.Count:N0} task{(tasks.Count == 1 ? "" : "s")} selected · {archives} Dropbox archive{(archives == 1 ? "" : "s")} needed";
        _summary.Foreground = new SolidColorBrush(Color.FromRgb(146, 153, 170));
    }

    private static bool TryParseSelection(string input, out IReadOnlyList<int> tasks, out string error)
    {
        var selected = new SortedSet<int>();
        var parts = input.Split([',', '\r', '\n', '\t', ';'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawPart in parts)
        {
            var bounds = rawPart.Split('-', StringSplitOptions.TrimEntries);
            if (bounds.Length is < 1 or > 2 || !int.TryParse(bounds[0], out var start) || start < 1)
            {
                tasks = [];
                error = $"'{rawPart}' is not a valid task number or range. Use entries like 3 or 60-71.";
                return false;
            }

            var rangeEnd = start;
            if (bounds.Length == 2 && (!int.TryParse(bounds[1], out rangeEnd) || rangeEnd < start))
            {
                tasks = [];
                error = $"'{rawPart}' is not a valid task number or range. Use entries like 3 or 60-71.";
                return false;
            }
            if ((long)rangeEnd - start > 9999)
            {
                tasks = [];
                error = "A single task range cannot contain more than 10,000 tasks.";
                return false;
            }
            for (var task = start; ; task++)
            {
                selected.Add(task);
                if (task == rangeEnd) break;
            }
        }

        if (selected.Count == 0)
        {
            tasks = [];
            error = "Enter at least one task number or range.";
            return false;
        }
        tasks = selected.ToArray();
        error = string.Empty;
        return true;
    }
}
