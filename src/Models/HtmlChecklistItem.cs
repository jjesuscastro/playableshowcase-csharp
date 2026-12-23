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
    private string? _dropboxFolderLink;
    private bool _dropboxSyncInProgress;
    private bool _dropboxSyncFailed;
    private string _comment = string.Empty;
    private readonly HashSet<string> _savedVideoPaths = new(StringComparer.OrdinalIgnoreCase);
    private int _savedVideoCount;
    private bool _taskStartAllowed = true;
    private bool _isCurrentHtml;
    public string Path { get; }
    public string DisplayName => System.IO.Path.GetFileName(Path);
    public string? GameName
    {
        get => _gameName;
        set => _gameName = value;
    }
    public string Comment
    {
        get => _comment;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_comment, value, StringComparison.Ordinal)) return;
            _comment = value;
            OnPropertyChanged();
        }
    }
    public string? DropboxFolderLink
    {
        get => _dropboxFolderLink;
        private set
        {
            if (string.Equals(_dropboxFolderLink, value, StringComparison.Ordinal)) return;
            _dropboxFolderLink = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DropboxLinkReady));
        }
    }
    public bool DropboxSyncInProgress
    {
        get => _dropboxSyncInProgress;
        private set { if (_dropboxSyncInProgress == value) return; _dropboxSyncInProgress = value; OnPropertyChanged(); }
    }
    public bool DropboxSyncFailed
    {
        get => _dropboxSyncFailed;
        private set { if (_dropboxSyncFailed == value) return; _dropboxSyncFailed = value; OnPropertyChanged(); }
    }
    public bool DropboxLinkReady => !string.IsNullOrWhiteSpace(DropboxFolderLink);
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
            OnPropertyChanged(nameof(StartTaskButtonText));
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
    public bool CanStartTask => _isCurrentHtml && _taskStartAllowed;
    public string StartTaskButtonText => TaskStartedAt.HasValue ? "Restart" : "Start";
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
    public bool TaskStartAllowed
    {
        get => _taskStartAllowed;
        set
        {
            if (_taskStartAllowed == value) return;
            _taskStartAllowed = value;
            OnPropertyChanged(nameof(CanStartTask));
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
    public IReadOnlyCollection<string> SavedVideoPaths => _savedVideoPaths;

    public void RestoreState(DateTime? taskStartedAt, DateTime? taskEndedAt, bool isCompleted, string? recordedFilePath,
        int savedVideoCount = 0, string? videoSaveFolderPath = null, string? gameName = null, string? comment = null,
        IEnumerable<string>? savedVideoPaths = null, string? dropboxFolderLink = null)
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
        Comment = comment ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(dropboxFolderLink)) SetDropboxFolderLink(dropboxFolderLink);
        _savedVideoPaths.Clear();
        if (savedVideoPaths is not null)
        {
            foreach (var savedPath in savedVideoPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
                _savedVideoPaths.Add(NormalizeSavedVideoPath(savedPath));
        }
        if (_savedVideoPaths.Count == 0 && SavedVideoCount > 0 && !string.IsNullOrWhiteSpace(recordedFilePath))
            _savedVideoPaths.Add(NormalizeSavedVideoPath(recordedFilePath));
    }

    public void MarkRecorded(string path)
    {
        RecordedFilePath = path;
        _videoSaveFolderPath = System.IO.Path.GetDirectoryName(path);
        if (_savedVideoPaths.Add(NormalizeSavedVideoPath(path))) SavedVideoCount++;
        IsCompleted = true;
    }

    private static string NormalizeSavedVideoPath(string path)
    {
        try { return System.IO.Path.GetFullPath(path); }
        catch (ArgumentException) { return path; }
        catch (NotSupportedException) { return path; }
        catch (System.IO.IOException) { return path; }
    }

    public void SetVideoSaveFolder(string path) => _videoSaveFolderPath = path;

    public void SetDropboxSyncing()
    {
        DropboxFolderLink = null;
        DropboxSyncInProgress = true;
        DropboxSyncFailed = false;
    }

    public void SetDropboxFolderLink(string link)
    {
        DropboxFolderLink = link;
        DropboxSyncInProgress = false;
        DropboxSyncFailed = false;
    }

    public void SetDropboxSyncFailed()
    {
        DropboxSyncInProgress = false;
        DropboxSyncFailed = true;
    }

    public void StartTask(DateTime time)
    {
        if (!IsCurrentHtml) return;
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

    public void SetTaskTimestamps(DateTime? startedAt, DateTime? endedAt)
    {
        if (endedAt.HasValue && !startedAt.HasValue)
            throw new ArgumentException("An end timestamp requires a start timestamp.", nameof(endedAt));
        if (startedAt.HasValue && endedAt.HasValue && endedAt < startedAt)
            throw new ArgumentException("The end timestamp must be at or after the start timestamp.", nameof(endedAt));

        TaskStartedAt = startedAt;
        TaskEndedAt = endedAt;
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
        timestamp.ToString("h:mm tt", System.Globalization.CultureInfo.CurrentCulture);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}


