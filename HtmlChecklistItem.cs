namespace PlayableRecorder;

public sealed class HtmlChecklistItem : System.ComponentModel.INotifyPropertyChanged
{
    public HtmlChecklistItem(string path) => Path = path;
    private bool _isCompleted;
    private DateTime? _taskStartedAt;
    private DateTime? _taskEndedAt;
    private bool _canStartAnotherTask = true;
    public string Path { get; }
    public string DisplayName => System.IO.Path.GetFileName(Path);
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
        }
    }
    public bool CanStartTask => TaskStartedAt is null && TaskEndedAt is null && _canStartAnotherTask;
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
    public bool CanEndTask => TaskStartedAt is not null && TaskEndedAt is null;

    public void StartTask(DateTime time)
    {
        if (CanStartTask) TaskStartedAt = time;
    }

    public void EndTask(DateTime time)
    {
        if (CanEndTask) TaskEndedAt = time;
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
                return TaskEndedAt is DateTime ended
                    ? $"{startText} - {FormatTaskTimestamp(ended)}"
                    : startText;
            }
            return IsCompleted ? "Recorded" : "To do";
        }
    }

    private static string FormatTaskTimestamp(DateTime timestamp) =>
        timestamp.ToString("h:mm:ss tt", System.Globalization.CultureInfo.CurrentCulture);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}


