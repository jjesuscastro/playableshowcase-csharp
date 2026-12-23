namespace PlayableRecorder;

public sealed class RecordingSession
{
    public int Version { get; set; } = 1;
    public DateTime SavedAt { get; set; } = DateTime.Now;
    public string? SelectedHtmlPath { get; set; }
    public string GameName { get; set; } = string.Empty;
    public string Iteration { get; set; } = "01";
    public DateTime RecordingDate { get; set; } = DateTime.Today;
    public int FrameRate { get; set; } = 60;
    public List<RecordingSessionItem> Items { get; set; } = [];
}

public sealed class RecordingSessionItem
{
    public string Path { get; set; } = string.Empty;
    public DateTime? TaskStartedAt { get; set; }
    public DateTime? TaskEndedAt { get; set; }
    public bool IsCompleted { get; set; }
    public string? RecordedFilePath { get; set; }
    public int SavedVideoCount { get; set; }
    public string? VideoSaveFolderPath { get; set; }
    public string? GameName { get; set; }
    public string? Comment { get; set; }
    public List<string> SavedVideoPaths { get; set; } = [];
    public string? DropboxFolderLink { get; set; }
}
