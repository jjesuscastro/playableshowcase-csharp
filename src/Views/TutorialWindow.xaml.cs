using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PlayableRecorder;

public partial class TutorialWindow : Window
{
    private sealed record TutorialPage(string Eyebrow, string Title, string Body);

    private static readonly TutorialPage[] Pages =
    [
        new("SESSION BASICS", "Save or load a session",
            "Use File > Save Session to save your HTML list, task timestamps, recording details, and progress to a JSON file. Use File > Load Session to pick up later. Keep the original HTMLs and saved MP4s in their folders; a session file stores their paths, not copies of those files."),
        new("STEP 1 OF 7", "Add today's HTMLs",
            "Click Add HTMLs or use File > Add HTMLs. In the file picker, select all HTMLs assigned for today's task (Ctrl+A selects everything in the current folder), then click Open. They will appear in the queue."),
        new("STEP 2 OF 7", "Start task timing",
            "When you begin working on an HTML, click Start on that item's row. This records its start timestamp. Start the next item only after ending the current one."),
        new("STEP 3 OF 7", "Record the playable",
            "Select the HTML you are working on, click Record, then play through to the end. Reach the Win or Lose screen when the game has one. If it has neither, record through its natural ending."),
        new("STEP 4 OF 7", "Stop and save the video",
            "Click Stop when the run is finished. Choose a name and location in the save dialog. The video is saved as an MP4; the default folder is your local Videos\\PlayableShowcase folder."),
        new("STEP 5 OF 7", "End task timing",
            "After recording every required video for this HTML, click End on its row. This records the end timestamp for the task."),
        new("STEP 6 OF 7", "Repeat for today's tasks",
            "For each remaining HTML, click Start, record the required runs, stop and save each MP4, then click End. Continue until you have completed all tasks assigned for today."),
        new("STEP 7 OF 7", "Copy sheets information",
            "Copy sheets information is for every HTML, with one row per item for Google Sheets. Choose timestamps, comments, video counts, or Dropbox links there. Use the separate Copy selected button for only the current HTML's timestamps, comment, video count, or link."),
    ];

    private int _pageIndex;

    public TutorialWindow()
    {
        InitializeComponent();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.png");
        if (File.Exists(iconPath)) AppIconImage.Source = new BitmapImage(new System.Uri(iconPath));
        ShowPage();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_pageIndex == 0) return;
        _pageIndex--;
        ShowPage();
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_pageIndex >= Pages.Length - 1) return;
        _pageIndex++;
        ShowPage();
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => Close();

    private void Finish_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowPage()
    {
        var page = Pages[_pageIndex];
        PageCounter.Text = $"{_pageIndex + 1} / {Pages.Length}";
        PageEyebrow.Text = page.Eyebrow;
        PageTitle.Text = page.Title;
        PageBody.Text = page.Body;
        ScreenshotImage.Source = CreateScreenshot(_pageIndex);
        PreviousButton.IsEnabled = _pageIndex > 0;
        NextButton.Visibility = _pageIndex < Pages.Length - 1 ? Visibility.Visible : Visibility.Collapsed;
        FinishButton.Visibility = _pageIndex == Pages.Length - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static BitmapSource CreateScreenshot(int pageIndex)
    {
        const double width = 740;
        const double height = 420;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            DrawRounded(dc, new Rect(0, 0, width, height), Color.FromRgb(12, 14, 19), Color.FromRgb(39, 44, 56), 1, 12);
            DrawRounded(dc, new Rect(1, 1, width - 2, 34), Color.FromRgb(16, 19, 26), Colors.Transparent, 0, 11);
            DrawText(dc, "Playable Showcase", 17, 8, 13, Color.FromRgb(232, 234, 240), true);
            DrawText(dc, "—", 694, 7, 15, Color.FromRgb(146, 153, 170));
            DrawText(dc, "□", 713, 8, 13, Color.FromRgb(146, 153, 170));
            DrawRounded(dc, new Rect(0, 35, width, 29), Color.FromRgb(16, 19, 26), Colors.Transparent, 0, 0);
            DrawText(dc, "File", 17, 41, 12, Color.FromRgb(242, 243, 247));
            DrawText(dc, "Help", 57, 41, 12, Color.FromRgb(146, 153, 170));

            DrawRounded(dc, new Rect(16, 75, 205, 286), Color.FromRgb(19, 22, 30), Color.FromRgb(39, 44, 56), 1, 10);
            DrawText(dc, "HTML QUEUE", 29, 88, 10, Color.FromRgb(146, 153, 170), true);
            DrawText(dc, "2 / 4 recorded", 29, 108, 12, Color.FromRgb(217, 219, 227));
            DrawRounded(dc, new Rect(25, 132, 187, 43), Color.FromRgb(25, 29, 39), Color.FromRgb(48, 54, 70), 1, 6);
            DrawText(dc, "Sample_A.html", 33, 138, 11, Color.FromRgb(242, 243, 247));
            DrawText(dc, "Started · 10:12 AM", 33, 155, 9, Color.FromRgb(146, 153, 170));
            DrawButton(dc, "Start", new Rect(145, 140, 30, 25), Color.FromRgb(32, 36, 49));
            DrawButton(dc, "End", new Rect(178, 140, 27, 25), Color.FromRgb(32, 36, 49));
            DrawRounded(dc, new Rect(25, 182, 187, 43), Color.FromRgb(19, 22, 30), Color.FromRgb(39, 44, 56), 1, 6);
            DrawText(dc, "Sample_B.html", 33, 188, 11, Color.FromRgb(242, 243, 247));
            DrawText(dc, "Not started", 33, 205, 9, Color.FromRgb(146, 153, 170));
            DrawButton(dc, "Start", new Rect(145, 190, 30, 25), Color.FromRgb(32, 36, 49));
            DrawButton(dc, "End", new Rect(178, 190, 27, 25), Color.FromRgb(32, 36, 49));

            DrawRounded(dc, new Rect(232, 75, 300, 286), Color.FromRgb(19, 22, 30), Color.FromRgb(39, 44, 56), 1, 10);
            DrawText(dc, "LIVE PREVIEW", 247, 88, 10, Color.FromRgb(146, 153, 170), true);
            DrawRounded(dc, new Rect(307, 113, 150, 234), Color.FromRgb(8, 9, 12), Color.FromRgb(48, 53, 68), 1, 8);
            DrawRounded(dc, new Rect(320, 126, 124, 208), Color.FromRgb(31, 29, 65), Colors.Transparent, 0, 4);
            DrawRounded(dc, new Rect(332, 139, 100, 54), Color.FromRgb(111, 65, 157), Colors.Transparent, 0, 7);
            DrawRounded(dc, new Rect(327, 213, 45, 44), Color.FromRgb(64, 141, 145), Colors.Transparent, 0, 8);
            DrawRounded(dc, new Rect(379, 213, 51, 44), Color.FromRgb(237, 164, 71), Colors.Transparent, 0, 8);
            DrawText(dc, "PLAYABLE", 345, 282, 10, Color.FromRgb(241, 242, 246), true);

            DrawRounded(dc, new Rect(543, 75, 181, 286), Color.FromRgb(19, 22, 30), Color.FromRgb(39, 44, 56), 1, 10);
            DrawButton(dc, "Add HTMLs", new Rect(557, 96, 153, 34), Color.FromRgb(32, 36, 49));
            DrawButton(dc, "Record", new Rect(557, 140, 153, 38), Color.FromRgb(128, 104, 248));
            DrawText(dc, "RECORDING DETAILS", 557, 192, 9, Color.FromRgb(146, 153, 170), true);
            DrawText(dc, "Game name", 557, 213, 10, Color.FromRgb(146, 153, 170));
            DrawRounded(dc, new Rect(557, 230, 153, 27), Color.FromRgb(17, 20, 28), Color.FromRgb(52, 57, 71), 1, 5);
            DrawText(dc, "My playable", 566, 236, 10, Color.FromRgb(217, 219, 227));
            DrawText(dc, "Outcome", 557, 271, 10, Color.FromRgb(146, 153, 170));
            DrawRounded(dc, new Rect(557, 288, 153, 27), Color.FromRgb(17, 20, 28), Color.FromRgb(52, 57, 71), 1, 5);
            DrawText(dc, "Win", 566, 294, 10, Color.FromRgb(217, 219, 227));

            DrawRounded(dc, new Rect(0, 370, width, 49), Color.FromRgb(16, 19, 26), Colors.Transparent, 0, 0);
            DrawButton(dc, "Copy sheets information", new Rect(25, 378, 187, 31), Color.FromRgb(32, 36, 49));
            DrawText(dc, "Ready", 234, 388, 10, Color.FromRgb(146, 153, 170));

            switch (pageIndex)
            {
                case 0:
                    DrawRounded(dc, new Rect(7, 59, 146, 106), Color.FromRgb(25, 29, 39), Color.FromRgb(57, 63, 78), 1, 5);
                    DrawText(dc, "Save Session", 20, 72, 11, Color.FromRgb(242, 243, 247));
                    DrawText(dc, "Load Session", 20, 101, 11, Color.FromRgb(242, 243, 247));
                    DrawText(dc, "Add HTMLs", 20, 130, 11, Color.FromRgb(146, 153, 170));
                    Highlight(dc, new Rect(11, 66, 137, 28));
                    Highlight(dc, new Rect(11, 95, 137, 28));
                    break;
                case 1:
                    Highlight(dc, new Rect(553, 92, 161, 42));
                    break;
                case 2:
                    Highlight(dc, new Rect(140, 135, 40, 35));
                    break;
                case 3:
                    Highlight(dc, new Rect(553, 136, 161, 46));
                    break;
                case 4:
                    DrawButton(dc, "■  Stop", new Rect(557, 140, 153, 38), Color.FromRgb(142, 45, 57));
                    Highlight(dc, new Rect(553, 136, 161, 46));
                    DrawRounded(dc, new Rect(245, 151, 330, 157), Color.FromRgb(28, 31, 41), Color.FromRgb(70, 76, 93), 1, 8);
                    DrawText(dc, "Save completed recording", 262, 167, 13, Color.FromRgb(242, 243, 247), true);
                    DrawText(dc, "File name:", 262, 204, 10, Color.FromRgb(146, 153, 170));
                    DrawRounded(dc, new Rect(262, 222, 290, 28), Color.FromRgb(17, 20, 28), Color.FromRgb(52, 57, 71), 1, 4);
                    DrawText(dc, "myplayable_mmddyyyy_01_win.mp4", 270, 228, 10, Color.FromRgb(217, 219, 227));
                    DrawButton(dc, "Save", new Rect(475, 265, 76, 27), Color.FromRgb(128, 104, 248));
                    break;
                case 5:
                    Highlight(dc, new Rect(174, 135, 36, 35));
                    break;
                case 6:
                    Highlight(dc, new Rect(25, 132, 187, 43));
                    Highlight(dc, new Rect(25, 182, 187, 43));
                    Highlight(dc, new Rect(553, 136, 161, 46));
                    break;
                case 7:
                    Highlight(dc, new Rect(20, 374, 197, 39));
                    DrawRounded(dc, new Rect(25, 252, 187, 116), Color.FromRgb(25, 29, 39), Color.FromRgb(57, 63, 78), 1, 6);
                    DrawText(dc, "Copy timestamps", 38, 260, 9, Color.FromRgb(242, 243, 247));
                    DrawText(dc, "Copy comments", 38, 282, 9, Color.FromRgb(242, 243, 247));
                    DrawText(dc, "Copy video count", 38, 304, 9, Color.FromRgb(242, 243, 247));
                    DrawText(dc, "Copy links", 38, 326, 9, Color.FromRgb(242, 243, 247));
                    DrawRounded(dc, new Rect(382, 269, 334, 91), Color.FromRgb(25, 29, 39), Color.FromRgb(57, 63, 78), 1, 6);
                    DrawText(dc, "Google Sheets", 394, 277, 10, Color.FromRgb(217, 219, 227), true);
                    DrawText(dc, "HTML                         Start Time       End Time", 394, 300, 9, Color.FromRgb(146, 153, 170));
                    DrawText(dc, "Sample_A.html         10:12:05 AM   10:26:42 AM", 394, 320, 9, Color.FromRgb(217, 219, 227));
                    DrawText(dc, "Sample_B.html         10:26:51 AM   10:39:13 AM", 394, 339, 9, Color.FromRgb(217, 219, 227));
                    break;
            }
        }

        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawButton(DrawingContext dc, string label, Rect rect, Color fill)
    {
        DrawRounded(dc, rect, fill, Color.FromRgb(48, 54, 70), 1, 6);
        var formatted = FormatText(label, 10, Color.FromRgb(244, 245, 248), true);
        dc.DrawText(formatted, new Point(rect.X + (rect.Width - formatted.Width) / 2, rect.Y + (rect.Height - formatted.Height) / 2 - 1));
    }

    private static void Highlight(DrawingContext dc, Rect rect) =>
        DrawRounded(dc, rect, Colors.Transparent, Color.FromRgb(183, 161, 255), 2, 8);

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

    private static FormattedText FormatText(string text, double size, Color color, bool bold) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, new SolidColorBrush(color), 1.0);
}
