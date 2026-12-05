using System.Diagnostics;

namespace ActivityLogger;

internal sealed class TrayApplication : ApplicationContext
{
    private const string AppName = "ActivityLogger";
    private readonly string _dataDirectory;
    private readonly TimeZoneInfo _timeZone = TimeZoneInfo.Local;
    private readonly Queue<ActivityInterval> _pending = new();
    private readonly WindowProbe _probe = new();
    private readonly CsvLog _csv;
    private readonly ActivityTimeline _timeline;
    private readonly WindowsMonitor _monitor;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly NotifyIcon _icon;
    private readonly Icon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _status;
    private readonly ToolStripMenuItem _pause;
    private readonly ToolStripMenuItem _upload;
    private readonly ToolStripMenuItem _discardUpload;
    private readonly CancellationTokenSource _shutdown = new();
    private AppSettings _settings;
    private HashSet<string> _hiddenTitles;
    private bool _locked;
    private bool _disconnected;
    private bool _sleeping;
    private bool _ending;
    private bool _disposed;
    private bool _uploading;
    private DateTimeOffset? _lastObservation;
    private ulong _lastTick;
    private ulong? _checkpointTick;
    private bool _recoverCheckpoint = true;
    private string? _writeError;

    internal TrayApplication(string dataDirectory)
    {
        _dataDirectory = dataDirectory;
        _settings = AppSettings.Load(dataDirectory);
        _hiddenTitles = new(_settings.HiddenTitleProcesses, StringComparer.OrdinalIgnoreCase);
        _csv = new(dataDirectory, _timeZone);
        _timeline = new(_timeZone, _pending.Enqueue);

        _menu = new ContextMenuStrip();
        _status = new ToolStripMenuItem { Enabled = false };
        _pause = new ToolStripMenuItem();
        _pause.Click += (_, _) => TogglePause();
        _menu.Items.Add(_status);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_pause);
        _menu.Items.Add("今日のCSVを書き出す", null, (_, _) => ExportToday());
        _upload = new ToolStripMenuItem();
        _upload.Click += async (_, _) => await UploadReportAsync();
        _discardUpload = new ToolStripMenuItem("送信待ちを取り消す");
        _discardUpload.Click += (_, _) => RunMenuAction(() =>
            ApplySettings(_settings with { PendingReportUpload = null }));
        _menu.Items.Add(_upload);
        _menu.Items.Add(_discardUpload);
        _menu.Items.Add("ログフォルダーを開く", null, (_, _) => OpenLogs());
        _menu.Items.Add("設定…", null, (_, _) => EditSettings());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("終了", null, (_, _) => Quit());

        _trayIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? (Icon)SystemIcons.Application.Clone();
        _icon = new NotifyIcon { Icon = _trayIcon, ContextMenuStrip = _menu, Text = AppName, Visible = true };

        _monitor = new WindowsMonitor();
        _monitor.ForegroundChanged += window => Observe(window);
        _monitor.SessionChanged += OnSessionChanged;
        _monitor.SleepChanged += OnSleepChanged;
        _monitor.SessionEnding += OnSessionEnding;

        _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        _timer.Tick += (_, _) =>
        {
            _monitor.TryRegisterSessionNotifications();
            DateTimeOffset now = Observe();
            if (SavePending() && (_checkpointTick is null || _lastTick - _checkpointTick >= 30000))
            {
                SaveCheckpoint(_timeline.Snapshot(now));
            }
        };

        Observe();
        UpdateStatus();
        _timer.Start();
    }

    private DateTimeOffset Observe(nint eventWindow = 0)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_ending)
        {
            return now;
        }

        ulong tick = Native.GetTickCount64();
        if (_lastObservation is { } previous &&
            (now - previous - TimeSpan.FromMilliseconds(tick - _lastTick)).Duration() > TimeSpan.FromSeconds(3))
        {
            // A wall-clock change must not become a long interval attributed to the last app.
            _timeline.Stop(previous);
        }

        _lastObservation = now;
        _lastTick = tick;
        ActivityState? forcedState = null;
        if (_sleeping)
        {
            forcedState = ActivityState.Sleeping;
        }
        else if (_locked || _disconnected)
        {
            forcedState = ActivityState.Locked;
        }

        TimeSpan? idle = null;
        WindowActivity? foreground = null;
        TimeSpan idleThreshold = TimeSpan.FromMinutes(_settings.IdleMinutes);
        if (!_settings.Paused && forcedState is null)
        {
            idle = Native.IdleFor(tick);
            if (idle is null || idle < idleThreshold)
            {
                nint window = eventWindow == 0 ? Native.GetForegroundWindow() : eventWindow;
                foreground = _probe.Read(window, _hiddenTitles);
            }
        }

        _timeline.Observe(now, foreground, forcedState, _settings.Paused, idle, idleThreshold);
        return now;
    }

    private void OnSessionChanged(int change)
    {
        switch (change)
        {
            case 1 or 3: // Console or remote connect
                _disconnected = false;
                break;
            case 2 or 4: // Console or remote disconnect
                _disconnected = true;
                break;
            case 7: // Lock
                _locked = true;
                break;
            case 8: // Unlock
                _locked = false;
                break;
            default:
                return;
        }

        Observe();
        SavePending();
    }

    private void OnSleepChanged(bool sleeping)
    {
        _sleeping = sleeping;
        Observe();
        SavePending();
    }

    private void OnSessionEnding()
    {
        _ending = true;
        _shutdown.Cancel();
        _timeline.Stop(DateTimeOffset.UtcNow);
        if (SavePending())
        {
            SaveCheckpoint(null);
        }
    }

    private bool SavePending()
    {
        try
        {
            if (_recoverCheckpoint)
            {
                _csv.RecoverCheckpoint();
                _recoverCheckpoint = false;
            }

            while (_pending.TryPeek(out ActivityInterval? interval))
            {
                _csv.Append(interval);
                _pending.Dequeue();
            }

            _writeError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _writeError = error.Message;
        }

        UpdateStatus();
        return _writeError is null;
    }

    private void SaveCheckpoint(ActivityInterval? interval)
    {
        try
        {
            _csv.SaveCheckpoint(interval);
            _checkpointTick = _lastTick;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _writeError = error.Message;
            UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        string status = _writeError is not null ? "CSVの保存を再試行中" : _timeline.State switch
        {
            ActivityState.Active => "記録中",
            ActivityState.Idle => "離席中",
            ActivityState.Locked => "ロック中",
            ActivityState.Sleeping => "スリープ中",
            ActivityState.Unavailable => "前面ウィンドウを取得できません",
            _ => "一時停止中"
        };
        if (_status.Text != status)
        {
            _status.Text = status;
            _icon.Text = $"{AppName} — {status}";
        }

        _pause.Text = _settings.Paused ? "記録を再開" : "記録を一時停止";
        bool pendingUpload = _settings.PendingReportUpload is not null;
        _upload.Enabled = !_uploading;
        _upload.Text = (_uploading, pendingUpload) switch
        {
            (true, _) => "OneDriveに送信中…",
            (_, true) => "送信待ちのCSVを再送",
            _ => "日報用CSVをOneDriveに送る"
        };
        _discardUpload.Visible = pendingUpload && !_uploading;
    }

    private void TogglePause() => RunMenuAction(() =>
    {
        ApplySettings(_settings with { Paused = !_settings.Paused });
    });

    private void EditSettings() => RunMenuAction(() =>
    {
        bool startup = LogonStartup.Enabled;
        using var dialog = new SettingsDialog(_settings, startup);
        if (dialog.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        ApplySettings(_settings with
        {
            IdleMinutes = dialog.IdleMinutes,
            HiddenTitleProcesses = dialog.HiddenTitleProcesses,
            OneDriveAccount = dialog.OneDriveAccount,
            OneDriveFolder = dialog.OneDriveFolder
        });
        if (startup != dialog.StartAtLogon)
        {
            LogonStartup.SetEnabled(dialog.StartAtLogon);
        }
    });

    private void ApplySettings(AppSettings settings)
    {
        settings.Save(_dataDirectory);
        _settings = settings;
        _hiddenTitles = new(_settings.HiddenTitleProcesses, StringComparer.OrdinalIgnoreCase);
        Observe();
        SavePending();
    }

    private void ExportToday() => RunMenuAction(() =>
    {
        string path = ExportCurrent(forUpload: false);
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true })?.Dispose();
    });

    private string ExportCurrent(bool forUpload)
    {
        DateTimeOffset now = Observe();
        if (!SavePending())
        {
            throw new InvalidOperationException($"記録を書き込めなかったため、CSVの出力は保留されました。\n\n{_writeError}");
        }

        DateTimeOffset local = TimeZoneInfo.ConvertTime(now, _timeZone);
        DateOnly day = DateOnly.FromDateTime(local.DateTime);
        string? fileName = forUpload
            ? FormattableString.Invariant($"activity-{day:yyyy-MM-dd}_{local:HHmmss}_{Guid.NewGuid():N}.csv") : null;
        return _csv.Export(day, _timeline.Snapshot(now), fileName);
    }

    private async Task UploadReportAsync()
    {
        if (_uploading || _ending)
        {
            return;
        }

        _uploading = true;
        UpdateStatus();
        try
        {
            string account = _settings.OneDriveAccount;
            string folder = _settings.OneDriveFolder;
            GraphUpload.ValidateDestination(account, folder);
            PendingUpload? pending = _settings.PendingReportUpload;
            if (pending is not null &&
                (!string.Equals(pending.Account, account, StringComparison.OrdinalIgnoreCase) || pending.Folder != folder))
            {
                throw new InvalidOperationException("送信待ちのCSVと現在の送信先が異なります。元の設定に戻すか、送信待ちを取り消してください。");
            }

            if (pending is null)
            {
                string path = ExportCurrent(forUpload: true);
                pending = new PendingUpload(Path.GetFileName(path), account, folder);
                ApplySettings(_settings with { PendingReportUpload = pending });
            }

            var client = new GraphUpload();
            CancellationToken token = _shutdown.Token;
            string csvPath = _csv.ExportPath(pending.FileName);
            try
            {
                await client.UploadAsync(pending, csvPath, token);
            }
            catch (GraphModuleMissingException)
            {
                if (MessageBox.Show(
                    "Microsoft.Graph.Authentication が必要です。PowerShell Galleryから現在のWindowsユーザー用にインストールし、アップロードを続けますか？",
                    AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    return;
                }

                await client.InstallModuleAsync(token);
                try
                {
                    await client.UploadAsync(pending, csvPath, token);
                }
                catch (GraphModuleMissingException)
                {
                    throw new InvalidOperationException("インストールしたGraphモジュールをPowerShellから読み込めませんでした。");
                }
            }

            if (!_ending)
            {
                ApplySettings(_settings with { PendingReportUpload = null });
                _icon.ShowBalloonTip(4000, AppName, $"OneDriveの「{folder}」に日報用CSVを送信しました。", ToolTipIcon.Info);
            }
        }
        catch (OperationCanceledException) when (_ending)
        {
        }
        catch (Exception error) when (IsMenuError(error))
        {
            if (!_ending)
            {
                ShowError(error.Message);
            }
        }
        finally
        {
            _uploading = false;
            if (!_ending)
            {
                UpdateStatus();
            }
        }
    }

    private void OpenLogs() => RunMenuAction(() =>
    {
        Directory.CreateDirectory(_csv.DirectoryPath);
        Process.Start(new ProcessStartInfo(_csv.DirectoryPath) { UseShellExecute = true })?.Dispose();
    });

    private void Quit()
    {
        if (_ending)
        {
            return;
        }

        _timeline.Stop(Observe());
        bool saved = SavePending();
        if (!saved && MessageBox.Show(
            $"保存待ちの区間があります。終了すると、この区間は失われる場合があります。\n\n{_writeError}\n\n終了しますか？",
            AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            Observe();
            UpdateStatus();
            return;
        }

        _ending = true;
        _shutdown.Cancel();
        if (saved)
        {
            SaveCheckpoint(null);
        }

        ExitThread();
    }

    private static void RunMenuAction(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (IsMenuError(error))
        {
            ShowError(error.Message);
        }
    }

    private static bool IsMenuError(Exception error) => error is IOException or UnauthorizedAccessException or
        System.ComponentModel.Win32Exception or System.Security.SecurityException or InvalidOperationException;

    private static void ShowError(string message) =>
        MessageBox.Show(message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _ending = true;
            _shutdown.Cancel();
            _shutdown.Dispose();
            _timer.Dispose();
            _monitor.Dispose();
            _icon.Dispose();
            _trayIcon.Dispose();
            _menu.Dispose();
        }

        base.Dispose(disposing);
    }
}
