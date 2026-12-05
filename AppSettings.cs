using System.Text.Json;
using Microsoft.Win32;

namespace ActivityLogger;

internal sealed record AppSettings
{
    internal const int MinimumIdleMinutes = 1;
    internal const int MaximumIdleMinutes = 120;
    private const string FileName = "settings.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public int IdleMinutes { get; init; } = 5;
    public string[] HiddenTitleProcesses { get; init; } = [];
    public bool Paused { get; init; }
    public string OneDriveAccount { get; init; } = "";
    public string OneDriveFolder { get; init; } = "";
    public PendingUpload? PendingReportUpload { get; init; }

    internal static AppSettings Load(string directory)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(directory, FileName)));
            return settings is null ? new() : settings with
            {
                IdleMinutes = Math.Clamp(settings.IdleMinutes, MinimumIdleMinutes, MaximumIdleMinutes),
                HiddenTitleProcesses = NormalizeProcesses(settings.HiddenTitleProcesses ?? []),
                OneDriveAccount = settings.OneDriveAccount?.Trim() ?? "",
                OneDriveFolder = settings.OneDriveFolder?.Trim() ?? ""
            };
        }
        catch (FileNotFoundException)
        {
            return new();
        }
        catch (DirectoryNotFoundException)
        {
            return new();
        }
    }

    internal void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, FileName);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            CsvLog.TryDelete(temporary);
        }
    }

    internal static string[] NormalizeProcesses(IEnumerable<string> processes) => processes
        .Select(name => name?.Trim())
        .Where(name => !string.IsNullOrEmpty(name))
        .Select(name => name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.exe")
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

internal static class LogonStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ActivityLogger";

    internal static bool Enabled
    {
        get
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string command &&
                string.Equals(command, $"\"{Environment.ProcessPath}\"", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }

        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルの場所を確認できません。");
        if (Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("自動起動を設定するには ActivityLogger.exe を直接起動してください。");
        }

        using RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        run.SetValue(ValueName, $"\"{exe}\"", RegistryValueKind.String);
    }
}
