using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ActivityLogger;

internal sealed class CsvLog(string dataDirectory, TimeZoneInfo timeZone)
{
    private const string Header = "start_at,end_at,duration_seconds,app,process,window_title,state\r\n";
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: true);
    private readonly string _checkpointPath = Path.Combine(dataDirectory, "current-interval.json");
    private readonly string _exportDirectory = Path.Combine(dataDirectory, "Exports");

    private sealed record Checkpoint(DateOnly Day, DateTimeOffset Start, DateTimeOffset End,
        string App, string Process, string Title, long LogLength);

    internal string DirectoryPath { get; } = Path.Combine(dataDirectory, "Logs");

    internal void Append(ActivityInterval interval)
    {
        Directory.CreateDirectory(DirectoryPath);
        AppendRow(LogPath(interval.Day), interval);
    }

    internal void RecoverCheckpoint()
    {
        string json;
        try
        {
            json = File.ReadAllText(_checkpointPath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        Checkpoint? saved = JsonSerializer.Deserialize<Checkpoint>(json);
        if (saved is not null && saved.End > saved.Start && LogLength(saved.Day) == saved.LogLength)
        {
            var window = new WindowActivity(0, 0, saved.App, saved.Process, saved.Title);
            Append(new ActivityInterval(saved.Day, saved.Start, saved.End, ActivityState.Active, window));
        }

        File.Delete(_checkpointPath);
    }

    internal void SaveCheckpoint(ActivityInterval? interval)
    {
        if (interval?.Window is not { } window)
        {
            File.Delete(_checkpointPath);
            return;
        }

        Directory.CreateDirectory(dataDirectory);
        var checkpoint = new Checkpoint(interval.Day, interval.Start, interval.End,
            window.App, window.Process, window.Title, LogLength(interval.Day));
        string temporary = _checkpointPath + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(checkpoint));
            File.Move(temporary, _checkpointPath, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    internal string Export(DateOnly day, ActivityInterval? running, string? fileName = null)
    {
        Directory.CreateDirectory(_exportDirectory);
        string destination = ExportPath(fileName ?? FileName(day));
        string temporary = Path.Combine(_exportDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            string log = LogPath(day);
            try
            {
                File.Copy(log, temporary);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                File.WriteAllText(temporary, Header, Utf8);
            }

            if (running?.Day == day)
            {
                AppendRow(temporary, running);
            }

            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    internal string ExportPath(string fileName) => Path.Combine(_exportDirectory, fileName);

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The original operation reports its own error.
        }
    }

    private static string FileName(DateOnly day) => $"activity-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv";

    private string LogPath(DateOnly day) => Path.Combine(DirectoryPath, FileName(day));

    private long LogLength(DateOnly day)
    {
        var file = new FileInfo(LogPath(day));
        return file.Exists ? file.Length : 0;
    }

    private void AppendRow(string path, ActivityInterval interval)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        long originalLength = stream.Seek(0, SeekOrigin.End);
        try
        {
            if (originalLength == 0)
            {
                stream.Write(Utf8.Preamble);
                stream.Write(Utf8.GetBytes(Header));
            }

            stream.Write(Utf8.GetBytes(FormatRow(interval)));
            stream.Flush();
        }
        catch (IOException)
        {
            stream.SetLength(originalLength);
            throw;
        }
    }

    private string FormatRow(ActivityInterval interval)
    {
        static string Escape(string? value) => $"\"{value?.Replace("\"", "\"\"")}\"";

        DateTimeOffset start = TimeZoneInfo.ConvertTime(interval.Start, timeZone);
        DateTimeOffset end = TimeZoneInfo.ConvertTime(interval.End, timeZone);
        decimal seconds = (end - start).Ticks / (decimal)TimeSpan.TicksPerSecond;
        return string.Join(',',
            start.ToString("O", CultureInfo.InvariantCulture),
            end.ToString("O", CultureInfo.InvariantCulture),
            seconds.ToString("0.#######", CultureInfo.InvariantCulture),
            Escape(interval.Window?.App),
            Escape(interval.Window?.Process),
            Escape(interval.Window?.Title),
            interval.State.ToString().ToLowerInvariant()) + "\r\n";
    }
}
