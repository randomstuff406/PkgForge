using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using PkgForge.Core;
using PkgForge.Core.Util;

namespace PkgForge.App.Infrastructure;

public enum JobState { Queued, Running, Done, Warning, Failed, Cancelled }

public readonly record struct JobResult(JobState State, string Message, string? OutputPath = null);

/// <summary>One unit of background work shown in the queue.</summary>
public sealed class Job : ObservableObject
{
    private JobState _state = JobState.Queued;
    private double _progress;
    private bool _indeterminate = true;
    private string _status = "Waiting";
    private string _result = "";
    private string? _outputPath;
    private readonly StringBuilder _log = new();
    private readonly Stopwatch _clock = new();
    private long _lastBytes;
    private TimeSpan _lastSample;
    private double _speed;

    public string Title { get; }
    public string Subtitle { get; }
    /// <summary>Icon glyph (Segoe Fluent Icons).</summary>
    public string Glyph { get; }
    internal Func<Job, CancellationToken, JobResult> Work { get; }
    internal CancellationTokenSource Cts { get; } = new();

    public Job(string title, string subtitle, string glyph, Func<Job, CancellationToken, JobResult> work)
    {
        Title = title;
        Subtitle = subtitle;
        Glyph = glyph;
        Work = work;
        CancelCommand = new RelayCommand(() => Cts.Cancel(), () => IsActive);
        OpenCommand = new RelayCommand(OpenOutput, () => OutputPath != null);
    }

    public ICommand CancelCommand { get; }
    public ICommand OpenCommand { get; }

    public JobState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(IsActive)); Raise(nameof(IsFinished)); Raise(nameof(StateText)); Raise(nameof(IsRunning));
            Raise(nameof(IsProblem)); Raise(nameof(IsSuccess));
        }
    }

    public bool IsActive => State is JobState.Queued or JobState.Running;
    public bool IsRunning => State == JobState.Running;
    public bool IsFinished => !IsActive;
    public bool IsProblem => State is JobState.Failed or JobState.Warning;
    public bool IsSuccess => State == JobState.Done;

    public string StateText => State switch
    {
        JobState.Queued => "Queued",
        JobState.Running => "Running",
        JobState.Done => "Done",
        JobState.Warning => "Done with notes",
        JobState.Failed => "Failed",
        _ => "Cancelled",
    };

    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public bool Indeterminate { get => _indeterminate; private set => Set(ref _indeterminate, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Result { get => _result; private set => Set(ref _result, value); }
    public string? OutputPath { get => _outputPath; private set { if (Set(ref _outputPath, value)) Raise(nameof(HasOutput)); } }
    public bool HasOutput => OutputPath != null;
    public string LogText => _log.ToString();

    /// <summary>Thread-safe progress sink for core operations.</summary>
    public IProgress<JobProgress> Reporter => new Sink(this);

    private sealed class Sink : IProgress<JobProgress>
    {
        private readonly Job _job;
        public Sink(Job job) => _job = job;
        public void Report(JobProgress value) => _job.OnProgress(value);
    }

    private void OnProgress(JobProgress p)
    {
        // Compute speed on the reporting thread; marshal only the finished strings
        string status;
        double fraction = p.Fraction;
        bool indeterminate = p.Total <= 0;
        if (indeterminate)
        {
            status = p.Stage;
        }
        else
        {
            var now = _clock.Elapsed;
            lock (_clock)
            {
                double dt = (now - _lastSample).TotalSeconds;
                if (dt >= 0.5)
                {
                    double inst = (p.Done - _lastBytes) / dt;
                    _speed = _speed <= 0 ? inst : _speed * 0.6 + inst * 0.4;
                    _lastBytes = p.Done;
                    _lastSample = now;
                }
            }
            var sb = new StringBuilder();
            sb.Append(p.Stage).Append("  ").Append(Format.Size(p.Done)).Append(" / ").Append(Format.Size(p.Total));
            if (_speed > 1024 && p.Done < p.Total)
            {
                sb.Append("  ·  ").Append(Format.Size((long)_speed)).Append("/s");
                double remaining = (p.Total - p.Done) / _speed;
                if (remaining is > 1 and < 360000) sb.Append("  ·  ").Append(Format.Duration(TimeSpan.FromSeconds(remaining))).Append(" left");
            }
            if (p.ItemsTotal > 1) sb.Append("  ·  ").Append(p.ItemsDone).Append('/').Append(p.ItemsTotal);
            status = sb.ToString();
        }
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (State != JobState.Running) return;
            Indeterminate = indeterminate;
            if (!indeterminate) Progress = fraction;
            Status = status;
        });
    }

    public void Log(string line)
    {
        lock (_log) _log.AppendLine(line);
        Application.Current?.Dispatcher.BeginInvoke(() => Raise(nameof(LogText)));
    }

    internal void Start()
    {
        _clock.Restart();
        State = JobState.Running;
        Status = "Starting";
    }

    internal void Finish(JobResult result)
    {
        _clock.Stop();
        Progress = result.State is JobState.Done or JobState.Warning ? 1 : Progress;
        Indeterminate = false;
        OutputPath = result.OutputPath;
        Result = result.Message;
        Status = $"{result.Message}";
        State = result.State;
        Log($"[{StateText}] {result.Message} ({Format.Duration(_clock.Elapsed)})");
        CommandManager.InvalidateRequerySuggested();
    }

    private void OpenOutput()
    {
        if (OutputPath == null) return;
        Shell.Reveal(OutputPath);
    }
}

/// <summary>Runs jobs one after another on a background thread and exposes them for binding.</summary>
public sealed class JobQueue : ObservableObject
{
    private readonly object _gate = new();
    private readonly Queue<Job> _pending = new();
    private bool _running;
    private Job? _current;

    public ObservableCollection<Job> Jobs { get; } = new();

    public Job? Current { get => _current; private set { if (Set(ref _current, value)) { Raise(nameof(IsBusy)); Raise(nameof(Summary)); } } }
    public bool IsBusy => Current != null;
    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    public string Summary
    {
        get
        {
            int waiting = PendingCount;
            if (Current != null) return waiting > 0 ? $"{Current.Title}  (+{waiting} waiting)" : Current.Title;
            int done = Jobs.Count(j => j.State is JobState.Done or JobState.Warning);
            int failed = Jobs.Count(j => j.State == JobState.Failed);
            if (Jobs.Count == 0) return "Ready";
            return failed > 0 ? $"{done} finished, {failed} failed" : $"{done} finished";
        }
    }

    public event Action<Job>? Finished;

    public void Enqueue(Job job)
    {
        Jobs.Insert(0, job);
        lock (_gate)
        {
            _pending.Enqueue(job);
            if (_running) { Raise(nameof(Summary)); return; }
            _running = true;
        }
        Raise(nameof(Summary));
        Task.Run(Pump);
    }

    public void CancelAll()
    {
        foreach (var j in Jobs.Where(j => j.IsActive).ToList()) j.Cts.Cancel();
    }

    public void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => j.IsFinished).ToList()) Jobs.Remove(j);
        Raise(nameof(Summary));
    }

    private void Pump()
    {
        while (true)
        {
            Job job;
            lock (_gate)
            {
                if (_pending.Count == 0) { _running = false; break; }
                job = _pending.Dequeue();
            }
            var ui = Application.Current?.Dispatcher;
            if (ui == null) return;
            JobResult result;
            if (job.Cts.IsCancellationRequested)
            {
                result = new JobResult(JobState.Cancelled, "Cancelled before it started.");
                ui.Invoke(() => { Current = job; job.Start(); });
            }
            else
            {
                ui.Invoke(() => { Current = job; job.Start(); });
                try
                {
                    result = job.Work(job, job.Cts.Token);
                }
                catch (OperationCanceledException)
                {
                    result = new JobResult(JobState.Cancelled, "Cancelled.");
                }
                catch (Exception e)
                {
                    result = new JobResult(JobState.Failed, e.Message);
                }
            }
            ui.Invoke(() =>
            {
                job.Finish(result);
                Current = null;
                Raise(nameof(Summary));
                Finished?.Invoke(job);
            });
        }
        Application.Current?.Dispatcher.BeginInvoke(() => Raise(nameof(Summary)));
    }
}

/// <summary>Small helpers for talking to Explorer and the default browser.</summary>
public static class Shell
{
    /// <summary>Opens a folder, or opens the containing folder with the file selected.</summary>
    public static void Reveal(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // Nothing useful to do if Explorer refuses
        }
    }

    /// <summary>Opens an http(s) address in the default browser. Anything else is ignored.</summary>
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    public static void Copy(string text)
    {
        try { Clipboard.SetDataObject(text, true); } catch { }
    }
}
