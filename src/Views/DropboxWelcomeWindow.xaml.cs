using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlayableRecorder;

public partial class DropboxWelcomeWindow : Window
{
    public bool ConnectRequested { get; private set; }
    public bool DontShowAgain => DontShowAgainCheckBox.IsChecked == true;

    public DropboxWelcomeWindow()
    {
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.png");
        if (File.Exists(iconPath)) AppIconImage.Source = new BitmapImage(new System.Uri(iconPath));
        WorkflowImage.Source = CreateWorkflowIllustration();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        ConnectRequested = true;
        Close();
    }

    private void NotNow_Click(object sender, RoutedEventArgs e) => Close();

    private static BitmapSource CreateWorkflowIllustration()
    {
        const double width = 740;
        const double height = 420;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            DrawRounded(dc, new Rect(0, 0, width, height), Color.FromRgb(12, 14, 19), Color.FromRgb(39, 44, 56), 1, 12);
            DrawRounded(dc, new Rect(1, 1, width - 2, 36), Color.FromRgb(16, 19, 26), Colors.Transparent, 0, 11);
            DrawText(dc, "HOW RECORDING LINKS REACH YOUR SHEET", 18, 11, 12, Color.FromRgb(232, 234, 240), true);

            DrawStepCard(dc, new Rect(20, 65, 210, 239), "1", "SAVE TO DROPBOX", "Save the MP4 in a folder synced by Dropbox.");
            DrawFolderIcon(dc, new Rect(82, 120, 86, 64));
            DrawRounded(dc, new Rect(105, 145, 45, 26), Color.FromRgb(128, 104, 248), Colors.Transparent, 0, 4);
            DrawText(dc, "MP4", 113, 152, 10, Colors.White, true);

            DrawArrow(dc, new Point(237, 177), new Point(264, 177));

            DrawStepCard(dc, new Rect(265, 65, 210, 239), "2", "GET FOLDER LINK", "The app waits for Dropbox to sync the video, then gets or creates its containing-folder link.");
            DrawLinkIcon(dc, 370, 151);
            DrawRounded(dc, new Rect(291, 183, 158, 28), Color.FromRgb(25, 29, 39), Color.FromRgb(48, 54, 70), 1, 5);
            DrawText(dc, "Link copied to clipboard", 305, 191, 10, Color.FromRgb(111, 226, 160), true);

            DrawArrow(dc, new Point(482, 177), new Point(509, 177));

            DrawStepCard(dc, new Rect(510, 65, 210, 239), "3", "PASTE INTO SHEETS", "Choose Copy sheets information → Copy links. Blank rows stay in place so each link matches its item.");
            DrawSheetIcon(dc, new Rect(570, 115, 90, 78));

            DrawRounded(dc, new Rect(20, 326, 700, 70), Color.FromRgb(16, 19, 26), Colors.Transparent, 0, 7);
            DrawText(dc, "PASTE RESULT", 36, 338, 9, Color.FromRgb(146, 153, 170), true);
            DrawText(dc, "Playable A", 37, 359, 10, Color.FromRgb(217, 219, 227));
            DrawText(dc, "dropbox.com/...", 120, 359, 10, Color.FromRgb(183, 161, 255));
            DrawLine(dc, new Point(290, 351), new Point(290, 385), Color.FromRgb(48, 54, 70));
            DrawText(dc, "Playable B", 310, 359, 10, Color.FromRgb(217, 219, 227));
            DrawText(dc, "(blank)", 393, 359, 10, Color.FromRgb(146, 153, 170));
            DrawText(dc, "Rows stay aligned when pasted as a column", 477, 359, 9, Color.FromRgb(146, 153, 170));
        }

        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawStepCard(DrawingContext dc, Rect rect, string number, string title, string body)
    {
        DrawRounded(dc, rect, Color.FromRgb(19, 22, 30), Color.FromRgb(39, 44, 56), 1, 9);
        DrawRounded(dc, new Rect(rect.X + 14, rect.Y + 14, 24, 24), Color.FromRgb(128, 104, 248), Colors.Transparent, 0, 12);
        DrawText(dc, number, rect.X + 22, rect.Y + 19, 11, Colors.White, true);
        DrawText(dc, title, rect.X + 48, rect.Y + 19, 9, Color.FromRgb(183, 161, 255), true);
        DrawTextBlock(dc, body, rect.X + 15, rect.Y + 152, rect.Width - 30, 12, Color.FromRgb(217, 219, 227));
    }

    private static void DrawFolderIcon(DrawingContext dc, Rect rect)
    {
        var folder = new StreamGeometry();
        using (var context = folder.Open())
        {
            context.BeginFigure(new Point(rect.X, rect.Y + 13), true, true);
            context.LineTo(new Point(rect.X + 32, rect.Y + 13), true, false);
            context.LineTo(new Point(rect.X + 40, rect.Y + 21), true, false);
            context.LineTo(new Point(rect.Right, rect.Y + 21), true, false);
            context.LineTo(new Point(rect.Right, rect.Bottom), true, false);
            context.LineTo(new Point(rect.X, rect.Bottom), true, false);
        }
        folder.Freeze();
        dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(183, 161, 255)), null, folder);
        DrawRounded(dc, new Rect(rect.X + 3, rect.Y + 26, rect.Width - 6, rect.Height - 30), Color.FromRgb(128, 104, 248), Colors.Transparent, 0, 5);
    }

    private static void DrawLinkIcon(DrawingContext dc, double centerX, double centerY)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(183, 161, 255)), 8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Brush.Freeze();
        dc.DrawRoundedRectangle(null, pen, new Rect(centerX - 45, centerY - 21, 56, 36), 17, 17);
        dc.DrawRoundedRectangle(null, pen, new Rect(centerX - 11, centerY - 21, 56, 36), 17, 17);
        var slash = new Pen(new SolidColorBrush(Color.FromRgb(111, 226, 160)), 7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        slash.Brush.Freeze();
        dc.DrawLine(slash, new Point(centerX - 12, centerY + 10), new Point(centerX + 12, centerY - 10));
    }

    private static void DrawSheetIcon(DrawingContext dc, Rect rect)
    {
        DrawRounded(dc, rect, Color.FromRgb(22, 39, 31), Color.FromRgb(61, 97, 71), 1, 5);
        DrawRounded(dc, new Rect(rect.X, rect.Y, rect.Width, 20), Color.FromRgb(35, 69, 47), Colors.Transparent, 0, 5);
        DrawText(dc, "HTML", rect.X + 7, rect.Y + 6, 8, Color.FromRgb(205, 235, 208), true);
        DrawText(dc, "FOLDER LINK", rect.X + 43, rect.Y + 6, 7, Color.FromRgb(205, 235, 208), true);
        for (var row = 1; row <= 3; row++)
            DrawLine(dc, new Point(rect.X + 4, rect.Y + 20 + row * 14), new Point(rect.Right - 4, rect.Y + 20 + row * 14), Color.FromRgb(54, 78, 60));
        DrawLine(dc, new Point(rect.X + 39, rect.Y + 20), new Point(rect.X + 39, rect.Bottom - 3), Color.FromRgb(54, 78, 60));
        DrawText(dc, "A", rect.X + 12, rect.Y + 26, 9, Color.FromRgb(217, 219, 227));
        DrawText(dc, "link", rect.X + 48, rect.Y + 26, 8, Color.FromRgb(183, 161, 255));
        DrawText(dc, "B", rect.X + 12, rect.Y + 40, 9, Color.FromRgb(217, 219, 227));
        DrawText(dc, "link", rect.X + 48, rect.Y + 40, 8, Color.FromRgb(183, 161, 255));
        DrawText(dc, "C", rect.X + 12, rect.Y + 54, 9, Color.FromRgb(217, 219, 227));
        DrawText(dc, "—", rect.X + 48, rect.Y + 54, 8, Color.FromRgb(146, 153, 170));
    }

    private static void DrawArrow(DrawingContext dc, Point start, Point end)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(128, 104, 248)), 2);
        pen.Brush.Freeze();
        dc.DrawLine(pen, start, end);
        dc.DrawLine(pen, end, new Point(end.X - 7, end.Y - 5));
        dc.DrawLine(pen, end, new Point(end.X - 7, end.Y + 5));
    }

    private static void DrawLine(DrawingContext dc, Point start, Point end, Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1);
        pen.Brush.Freeze();
        dc.DrawLine(pen, start, end);
    }

    private static void DrawRounded(DrawingContext dc, Rect rect, Color fill, Color stroke, double thickness, double radius)
    {
        var brush = new SolidColorBrush(fill);
        brush.Freeze();
        var pen = new Pen(new SolidColorBrush(stroke), thickness);
        pen.Brush.Freeze();
        dc.DrawRoundedRectangle(brush, thickness > 0 ? pen : null, rect, radius, radius);
    }

    private static void DrawText(DrawingContext dc, string text, double x, double y, double size, Color color, bool bold = false) =>
        dc.DrawText(FormatText(text, size, color, bold), new Point(x, y));

    private static void DrawTextBlock(DrawingContext dc, string text, double x, double y, double width, double size, Color color)
    {
        var formatted = FormatText(text, size, color, false);
        formatted.MaxTextWidth = width;
        formatted.MaxTextHeight = 58;
        dc.DrawText(formatted, new Point(x, y));
    }

    private static FormattedText FormatText(string text, double size, Color color, bool bold) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, new SolidColorBrush(color), 1.0);
}
