using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace PlayableRecorder;

internal sealed class TimestampEditorWindow : Window
{
    private readonly DateTime _startBase;
    private readonly DateTime _endBase;
    private readonly TextBox _startHour;
    private readonly TextBox _startMinute;
    private readonly ComboBox _startPeriod;
    private readonly TextBox _endHour;
    private readonly TextBox _endMinute;
    private readonly ComboBox _endPeriod;
    private readonly TextBlock _errorText;

    public DateTime? StartedAt { get; private set; }
    public DateTime? EndedAt { get; private set; }

    public TimestampEditorWindow(DateTime? startedAt, DateTime? endedAt)
    {
        Title = "Edit timestamps";
        Width = 390;
        SizeToContent = SizeToContent.Height;
        MinHeight = 250;
        MaxHeight = 380;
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
        Background = (Brush)Application.Current.FindResource("AppBackgroundBrush");
        Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247));
        FontFamily = new FontFamily("Segoe UI");
        var now = DateTime.Now;
        _startBase = startedAt ?? now;
        _endBase = endedAt ?? now;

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
                Source = new BitmapImage(new System.Uri(iconPath)),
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
            Text = "· Edit timestamps",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(146, 153, 170)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        });
        titleBar.Children.Add(titleContent);
        var closeButton = new Button
        {
            Content = "\u00D7",
            Style = (Style)Application.Current.FindResource("WindowCloseButtonStyle"),
            ToolTip = "Close"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeButton, true);
        closeButton.Click += (_, _) => Close();
        Grid.SetColumn(closeButton, 1);
        titleBar.Children.Add(closeButton);
        root.Children.Add(titleBar);

        var content = new StackPanel { Margin = new Thickness(18) };
        Grid.SetRow(content, 1);
        root.Children.Add(content);
        content.Children.Add(new TextBlock
        {
            Text = "Empty timestamps default to current time.",
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Foreground = (Brush)Application.Current.FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        });

        var fields = new Grid { Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = HorizontalAlignment.Center };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddTimeFields(fields, "Start", _startBase, 0, out _startHour, out _startMinute, out _startPeriod);
        AddTimeFields(fields, "End", _endBase, 1, out _endHour, out _endMinute, out _endPeriod);
        content.Children.Add(fields);

        _errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(255, 119, 119)),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6)
        };
        content.Children.Add(_errorText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var saveButton = new Button
        {
            Content = "Save",
            IsDefault = true,
            MinWidth = 76,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("PrimaryButtonStyle")
        };
        saveButton.Click += Save_Click;
        var cancelButton = new Button { Content = "Cancel", IsCancel = true, MinWidth = 76, Padding = new Thickness(10, 5, 10, 5) };
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);
        content.Children.Add(buttons);

        Content = root;
        Loaded += (_, _) => _startHour.Focus();
    }

    private static void AddTimeFields(Grid grid, string label, DateTime value, int row,
        out TextBox hour, out TextBox minute, out ComboBox period)
    {
        var labelText = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 0, 8, 8)
        };
        Grid.SetRow(labelText, row);
        grid.Children.Add(labelText);

        var hourValue = (value.Hour % 12 is 0 ? 12 : value.Hour % 12).ToString(CultureInfo.InvariantCulture);
        var minuteValue = value.ToString("mm", CultureInfo.InvariantCulture);
        hour = CreateNumberBox(hourValue);
        minute = CreateNumberBox(minuteValue);
        period = new ComboBox
        {
            ItemsSource = new[] { "AM", "PM" },
            SelectedIndex = value.Hour < 12 ? 0 : 1,
            Margin = new Thickness(8, 0, 0, 8),
            Padding = new Thickness(5, 3, 5, 3),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        Grid.SetRow(hour, row);
        Grid.SetColumn(hour, 1);
        grid.Children.Add(hour);
        var separator = new TextBlock { Text = ":", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 8) };
        Grid.SetRow(separator, row);
        Grid.SetColumn(separator, 2);
        grid.Children.Add(separator);
        Grid.SetRow(minute, row);
        Grid.SetColumn(minute, 3);
        grid.Children.Add(minute);
        Grid.SetRow(period, row);
        Grid.SetColumn(period, 4);
        grid.Children.Add(period);
    }

    private static TextBox CreateNumberBox(string value)
    {
        var input = new TextBox
        {
            Text = value,
            MaxLength = 2,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(7, 5, 7, 5),
            Background = (Brush)Application.Current.FindResource("PanelRaisedBrush"),
            Foreground = new SolidColorBrush(Color.FromRgb(242, 243, 247)),
            BorderBrush = (Brush)Application.Current.FindResource("StrokeBrush"),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        input.PreviewTextInput += (_, e) => e.Handled = e.Text.Any(character => !char.IsDigit(character));
        return input;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildTimestamp(_startBase, _startHour.Text, _startMinute.Text, _startPeriod.SelectedItem as string, out var startedAt) ||
            !TryBuildTimestamp(_endBase, _endHour.Text, _endMinute.Text, _endPeriod.SelectedItem as string, out var endedAt))
        {
            _errorText.Text = "Hour must be 1–12 and minute must be 00–59.";
            return;
        }

        if (endedAt < startedAt)
            endedAt = endedAt.AddDays(1);
        StartedAt = startedAt;
        EndedAt = endedAt;
        DialogResult = true;
    }

    private static bool TryBuildTimestamp(DateTime dateBase, string hourText, string minuteText, string? period, out DateTime timestamp)
    {
        if (!int.TryParse(hourText, NumberStyles.None, CultureInfo.InvariantCulture, out var hour) || hour is < 1 or > 12 ||
            !int.TryParse(minuteText, NumberStyles.None, CultureInfo.InvariantCulture, out var minute) || minute is < 0 or > 59 ||
            period is not ("AM" or "PM"))
        {
            timestamp = default;
            return false;
        }

        var hour24 = hour % 12 + (period == "PM" ? 12 : 0);
        timestamp = dateBase.Date.AddHours(hour24).AddMinutes(minute).AddSeconds(dateBase.Second);
        return true;
    }
}
