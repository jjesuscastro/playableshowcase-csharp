namespace PlayableRecorder;

public sealed class HtmlChecklistItem : System.ComponentModel.INotifyPropertyChanged
{
    public HtmlChecklistItem(string path) => Path = path;
    private bool _isCompleted;
    private DateTime? _taskStartedAt;
    private DateTime? _taskEndedAt;
    private string? _recordedFilePath;
    private string? _videoSaveFolderPath;
    private string? _gameName;
    private int _savedVideoCount;
    private bool _canStartAnotherTask = true;
    private bool _isCurrentHtml;
    public string Path { get; }
    public string DisplayName => System.IO.Path.GetFileName(Path);
    public string? GameName
    {
        get => _gameName;
        set => _gameName = value;
    }
    public DateTime? TaskStartedAt
    {
        get => _taskStartedAt;
        private set
        {
            if (_taskStartedAt == value) return;
            _taskStartedAt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStartTask));
            OnPropertyChanged(nameof(CanEndTask));
            OnPropertyChanged(nameof(StatusText));
        }
    }
    public DateTime? TaskEndedAt
    {
        get => _taskEndedAt;
        private set
        {
            if (_taskEndedAt == value) return;
            _taskEndedAt = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStartTask));
            OnPropertyChanged(nameof(CanEndTask));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StartTaskButtonText));
        }
    }
    public bool CanStartTask => (TaskStartedAt is null || TaskEndedAt.HasValue) && _canStartAnotherTask && _isCurrentHtml;
    public string StartTaskButtonText => TaskEndedAt.HasValue ? "Restart" : "Start";
    public bool CanStartAnotherTask
    {
        get => _canStartAnotherTask;
        set
        {
            if (_canStartAnotherTask == value) return;
            _canStartAnotherTask = value;
            OnPropertyChanged(nameof(CanStartTask));
        }
    }
    public bool IsCurrentHtml
    {
        get => _isCurrentHtml;
        set
        {
            if (_isCurrentHtml == value) return;
            _isCurrentHtml = value;
            OnPropertyChanged(nameof(CanStartTask));
            OnPropertyChanged(nameof(CanEndTask));
        }
    }
    public bool CanEndTask => TaskStartedAt is not null && TaskEndedAt is null && IsCurrentHtml;

    public string? RecordedFilePath
    {
        get => _recordedFilePath;
        private set => _recordedFilePath = value;
    }

    public string? VideoSaveFolderPath => _videoSaveFolderPath;
    public int SavedVideoCount
    {
        get => _savedVideoCount;
        private set
        {
            if (_savedVideoCount == value) return;
            _savedVideoCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public void RestoreState(DateTime? taskStartedAt, DateTime? taskEndedAt, bool isCompleted, string? recordedFilePath,
        int savedVideoCount = 0, string? videoSaveFolderPath = null, string? gameName = null)
    {
        TaskStartedAt = taskStartedAt;
        TaskEndedAt = taskEndedAt;
        IsCompleted = isCompleted;
        RecordedFilePath = recordedFilePath;
        SavedVideoCount = savedVideoCount > 0 ? savedVideoCount : isCompleted && recordedFilePath is not null ? 1 : 0;
        _videoSaveFolderPath = string.IsNullOrWhiteSpace(videoSaveFolderPath)
            ? recordedFilePath is null ? null : System.IO.Path.GetDirectoryName(recordedFilePath)
            : videoSaveFolderPath;
        GameName = gameName;
    }

    public void MarkRecorded(string path)
    {
        RecordedFilePath = path;
        _videoSaveFolderPath = System.IO.Path.GetDirectoryName(path);
        SavedVideoCount++;
        IsCompleted = true;
    }

    public void SetVideoSaveFolder(string path) => _videoSaveFolderPath = path;

    public void StartTask(DateTime time)
    {
        if (!CanStartTask) return;
        TaskStartedAt = time;
        TaskEndedAt = null;
    }

    public void EndTask(DateTime time)
    {
        if (CanEndTask) TaskEndedAt = time;
    }

    public void EndTaskForRecording(DateTime time)
    {
        if (TaskStartedAt.HasValue && !TaskEndedAt.HasValue) TaskEndedAt = time;
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set { if (_isCompleted == value) return; _isCompleted = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); }
    }
    public string StatusText
    {
        get
        {
            if (TaskStartedAt is DateTime started)
            {
                var startText = FormatTaskTimestamp(started);
                var taskText = TaskEndedAt is DateTime ended
                    ? $"{startText} - {FormatTaskTimestamp(ended)}"
                    : startText;
                return SavedVideoCount > 0 ? $"{taskText} · {SavedVideoCount} video(s)" : taskText;
            }
            return SavedVideoCount > 0 ? $"{SavedVideoCount} video(s) saved" : IsCompleted ? "Recorded" : "To do";
        }
    }

    private static string FormatTaskTimestamp(DateTime timestamp) =>
        timestamp.ToString("h:mm:ss tt", System.Globalization.CultureInfo.CurrentCulture);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}


