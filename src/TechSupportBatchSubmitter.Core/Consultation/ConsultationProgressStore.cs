using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TechSupportBatchSubmitter.Core.Consultation;

public enum ConsultationProgressState
{
    CreateUnverified,
    ReadyToHandle,
    HandleUnverified,
    Handled
}

public sealed record ConsultationProgress(
    ConsultationProgressState State,
    string? Number,
    string SenderId,
    string HandlerId,
    string AttemptId,
    string[] PreviouslyKnownNumbers,
    string? ImportId = null);

public sealed class ConsultationProgressStore(string directory)
{
    public IReadOnlyDictionary<string, ConsultationProgress> Read(string workbookPath)
    {
        var (_, path) = PathFor(workbookPath);
        return Load(path);
    }

    public bool TryChange(
        string workbookPath, string key, ConsultationProgress? expected, ConsultationProgress updated)
    {
        var (id, path) = PathFor(workbookPath);
        using var mutex = new Mutex(false, $"Local\\ProvincialConsultation-{id}");
        bool locked;
        try
        {
            locked = mutex.WaitOne(TimeSpan.FromSeconds(4));
        }
        catch (AbandonedMutexException)
        {
            locked = true;
        }

        if (!locked) throw new IOException("这张清单的进度正在由另一窗口写入。");
        try
        {
            var rows = Load(path);
            rows.TryGetValue(key, out var current);
            if (!SameVersion(current, expected)) return false;
            rows[key] = updated;
            WriteJson(path, rows);
            return true;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    public string? LastWorkbook()
    {
        var path = Path.Combine(directory, "last-workbook.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<string>(File.ReadAllBytes(path)) : null;
    }

    public void SetLastWorkbook(string path) => WriteJson(Path.Combine(directory, "last-workbook.json"), path);

    private (string Id, string Path) PathFor(string workbookPath)
    {
        var normalized = Path.GetFullPath(workbookPath).ToUpperInvariant();
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return (id, Path.Combine(directory, $"{id}.json"));
    }

    private static Dictionary<string, ConsultationProgress> Load(string path) =>
        File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, ConsultationProgress>>(File.ReadAllBytes(path))
                ?? throw new InvalidDataException("清单进度记录无法读取。")
            : new(StringComparer.Ordinal);

    private static bool SameVersion(ConsultationProgress? a, ConsultationProgress? b) =>
        a?.AttemptId == b?.AttemptId && a?.State == b?.State && a?.Number == b?.Number;

    private void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
