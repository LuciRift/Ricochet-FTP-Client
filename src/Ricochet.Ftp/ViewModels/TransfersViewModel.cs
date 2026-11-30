using System.Collections.ObjectModel;
using Ricochet.Ftp.Core.Transfers;
using Ricochet.Ftp.Design;
using Ricochet.Ftp.Services;

namespace Ricochet.Ftp.ViewModels;

/// <summary>One transfer in the queue.</summary>
/// <remarks>
/// Copies its numbers from the <see cref="TransferItem"/> when the shell's
/// timer calls <see cref="Refresh"/>, four times a second, rather than being
/// called back on every chunk from a worker thread.
/// </remarks>
public sealed class TransferRow : Observable
{
    private readonly TransferQueue _queue;
    private TransferState _state;
    private double _percent;
    private string _progress = string.Empty;
    private string _speed = string.Empty;

    public TransferRow(TransferItem item, TransferQueue queue)
    {
        Item = item;
        _queue = queue;
        Pause = new Command(() => _queue.Pause(Item));
        Resume = new Command(() => _queue.Resume(Item));
        Retry = new Command(() => _queue.Retry(Item));
        Cancel = new Command(() => _queue.Cancel(Item));
        Refresh();
    }

    public TransferItem Item { get; }

    public Command Pause { get; }

    public Command Resume { get; }

    public Command Retry { get; }

    public Command Cancel { get; }

    public string Name => Item.Name;

    public string Glyph => Item.IsDirectory ? Glyphs.Folder : Item.Direction == TransferDirection.Upload ? Glyphs.Upload : Glyphs.Download;

    public string Route => Item.Direction == TransferDirection.Upload
        ? $"{Item.LocalPath}  →  {Item.Site.Name}:{Item.RemotePath}"
        : $"{Item.Site.Name}:{Item.RemotePath}  →  {Item.LocalPath}";

    public string DirectionLabel => Item.Direction == TransferDirection.Upload ? "Upload" : "Download";

    public TransferState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(StateLabel));
            Raise(nameof(Tone));
            Raise(nameof(CanPause));
            Raise(nameof(CanResume));
            Raise(nameof(CanRetry));
            Raise(nameof(CanCancel));
            Raise(nameof(ShowBar));
        }
    }

    public string StateLabel => _state switch
    {
        TransferState.Queued => "Queued",
        TransferState.Running => Item.IsDirectory ? "Listing" : "Moving",
        TransferState.Paused => "Paused",
        TransferState.Done => "Done",
        TransferState.Skipped => "Skipped",
        TransferState.Failed => "Failed",
        TransferState.Cancelled => "Cancelled",
        _ => _state.ToString(),
    };

    public string Tone => _state switch
    {
        TransferState.Done => "ok",
        TransferState.Paused => "warn",
        TransferState.Failed => "bad",
        TransferState.Skipped or TransferState.Cancelled => "muted",
        _ => "accent",
    };

    public double Percent
    {
        get => _percent;
        private set => Set(ref _percent, value);
    }

    public string Progress
    {
        get => _progress;
        private set => Set(ref _progress, value);
    }

    public string Speed
    {
        get => _speed;
        private set => Set(ref _speed, value);
    }

    public string Error => Item.Error ?? string.Empty;

    public bool HasError => !string.IsNullOrEmpty(Item.Error);

    public bool ShowBar => _state is TransferState.Running or TransferState.Paused || (_state == TransferState.Queued && Item.Transferred > 0);

    public bool CanPause => _state is TransferState.Queued or TransferState.Running;

    public bool CanResume => _state == TransferState.Paused;

    public bool CanRetry => _state is TransferState.Failed or TransferState.Cancelled;

    public bool CanCancel => !Item.IsFinished;

    public bool IsActive => _state is TransferState.Queued or TransferState.Running or TransferState.Paused;

    public void Refresh()
    {
        State = Item.State;
        Percent = Item.Fraction * 100;
        if (Item.IsDirectory)
        {
            Progress = _state == TransferState.Done ? "Folder expanded" : "Folder";
        }
        else if (_state == TransferState.Done)
        {
            Progress = Humanise.Bytes(Item.Size);
        }
        else
        {
            Progress = Item.Size > 0
                ? $"{Humanise.Bytes(Item.Transferred)} of {Humanise.Bytes(Item.Size)}"
                : Humanise.Bytes(Item.Transferred);
        }
        Speed = _state == TransferState.Running && !Item.IsDirectory
            ? string.Join(" · ", new[] { Humanise.Speed(Item.BytesPerSecond), Humanise.Eta(Item.Eta) }.Where(s => s.Length > 0))
            : string.Empty;
        Raise(nameof(Error));
        Raise(nameof(HasError));
    }
}

/// <summary>The Transfers page: the queue, filtered by state.</summary>
public sealed class TransfersViewModel : Observable
{
    private readonly ShellViewModel _shell;
    private readonly Action<Action> _ui;
    private readonly Dictionary<Guid, TransferRow> _rows = [];
    private string _tab = "active";
    private int _activeCount;
    private int _failedCount;
    private bool _anyDoneSinceDrain;

    public TransfersViewModel(ShellViewModel shell, Action<Action> ui)
    {
        _shell = shell;
        _ui = ui;
        var queue = shell.Queue;

        queue.Added += item => _ui(() => Add(item));
        queue.Changed += item => _ui(() => OnChanged(item));
        queue.Drained += () => _ui(OnDrained);

        PauseAll = new Command(queue.PauseAll);
        ResumeAll = new Command(queue.ResumeAll);
        RetryFailed = new Command(queue.RetryFailed);
        ClearDone = new Command(ClearFinished);
    }

    public ObservableCollection<TransferRow> Visible { get; } = [];

    public Command PauseAll { get; }

    public Command ResumeAll { get; }

    public Command RetryFailed { get; }

    public Command ClearDone { get; }

    public string Tab
    {
        get => _tab;
        set
        {
            if (Set(ref _tab, value)) Rebuild();
        }
    }

    public int ActiveCount
    {
        get => _activeCount;
        private set => Set(ref _activeCount, value);
    }

    public int FailedCount
    {
        get => _failedCount;
        private set
        {
            if (Set(ref _failedCount, value)) Raise(nameof(HasFailures));
        }
    }

    public bool HasFailures => FailedCount > 0;

    public bool ShowEmpty => Visible.Count == 0;

    public string EmptyTitle => _tab switch
    {
        "failed" => "Nothing failed",
        "done" => "Nothing finished yet",
        _ => "Nothing in flight",
    };

    public string EmptyMessage => _tab switch
    {
        "failed" => "Transfers that can't finish after three tries show up here with the reason.",
        "done" => "Finished transfers collect here until you clear them.",
        _ => "Drop files on a connected site to upload them, or select files there and press Download.",
    };

    public double TotalSpeed => _rows.Values.Where(r => r.State == TransferState.Running).Sum(r => r.Item.BytesPerSecond);

    public string Summary
    {
        get
        {
            var running = _rows.Values.Count(r => r.State == TransferState.Running);
            var queued = _rows.Values.Count(r => r.State == TransferState.Queued);
            var done = _rows.Values.Count(r => r.State == TransferState.Done);
            return $"{running} moving · {queued} waiting · {done} done · {FailedCount} failed";
        }
    }

    /// <summary>Called four times a second by the shell's timer.</summary>
    public void Refresh()
    {
        foreach (var row in _rows.Values)
        {
            if (row.Item.State is TransferState.Running || row.State != row.Item.State) row.Refresh();
        }
        Raise(nameof(Summary));
    }

    private void Add(TransferItem item)
    {
        var row = new TransferRow(item, _shell.Queue);
        _rows[item.Id] = row;
        if (Fits(row)) Visible.Add(row);
        Recount();
    }

    private void OnChanged(TransferItem item)
    {
        if (!_rows.TryGetValue(item.Id, out var row)) return;
        var before = row.State;
        row.Refresh();

        var fits = Fits(row);
        var shown = Visible.Contains(row);
        if (fits && !shown) Visible.Add(row);
        else if (!fits && shown) Visible.Remove(row);
        Recount();

        if (before != row.State)
        {
            if (row.State == TransferState.Done && !item.IsDirectory)
            {
                _anyDoneSinceDrain = true;
                _shell.Sounds.Play(Sound.FileDone);
            }
            else if (row.State == TransferState.Failed)
            {
                _shell.Sounds.Play(Sound.Error);
            }
        }
    }

    private void OnDrained()
    {
        if (_anyDoneSinceDrain) _shell.Sounds.Play(Sound.QueueDone);
        _anyDoneSinceDrain = false;
        Recount();
    }

    private bool Fits(TransferRow row) => _tab switch
    {
        "active" => row.IsActive,
        "done" => row.State is TransferState.Done or TransferState.Skipped,
        "failed" => row.State is TransferState.Failed or TransferState.Cancelled,
        _ => true,
    };

    private void Rebuild()
    {
        Visible.Clear();
        foreach (var row in _rows.Values.OrderBy(r => r.Item.QueuedAt))
        {
            if (Fits(row)) Visible.Add(row);
        }
        Raise(nameof(EmptyTitle));
        Raise(nameof(EmptyMessage));
        Raise(nameof(ShowEmpty));
    }

    private void ClearFinished()
    {
        foreach (var item in _shell.Queue.ClearFinished())
        {
            if (_rows.Remove(item.Id, out var row)) Visible.Remove(row);
        }
        Recount();
    }

    private void Recount()
    {
        ActiveCount = _rows.Values.Count(r => r.State is TransferState.Queued or TransferState.Running);
        FailedCount = _rows.Values.Count(r => r.State == TransferState.Failed);
        Raise(nameof(ShowEmpty));
        Raise(nameof(Summary));
    }
}
