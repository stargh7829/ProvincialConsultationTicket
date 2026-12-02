using System.Text.Json;

namespace TechSupportBatchSubmitter.Core.Consultation;

public sealed record ConsultationImportBatch(string Id, string SourcePath, DateTimeOffset ImportedAt)
{
    public string FileName => Path.GetFileName(SourcePath);
    public string DisplayName => $"{FileName}  ·  {ImportedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
}

public sealed class ConsultationImportStore(string directory)
{
    public IReadOnlyList<ConsultationImportBatch> List()
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.json")
            .Select(path => JsonSerializer.Deserialize<ConsultationImportBatch>(File.ReadAllBytes(path))
                ?? throw new InvalidDataException("导入批次信息无法读取。"))
            .OrderByDescending(batch => batch.ImportedAt)
            .ThenByDescending(batch => batch.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public (ConsultationImportBatch Batch, ConsultationWorkbook Workbook) Add(
        string sourcePath, ConsultationWorkbookReader reader, CancellationToken token)
    {
        if (!string.Equals(Path.GetExtension(sourcePath), ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("请选择 .xlsx 格式的咨询工单录入模板。");
        }
        token.ThrowIfCancellationRequested();
        var batch = new ConsultationImportBatch(Guid.NewGuid().ToString("N"), Path.GetFullPath(sourcePath),
            DateTimeOffset.Now);
        Directory.CreateDirectory(directory);
        var snapshot = SnapshotPath(batch);
        var staging = Path.Combine(directory, $"{batch.Id}.tmp");
        try
        {
            using (var source = new FileStream(batch.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var target = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write))
            {
                source.CopyTo(target);
                target.Flush(flushToDisk: true);
            }
            var workbook = reader.Read(snapshot, token);
            token.ThrowIfCancellationRequested();
            batch = batch with { ImportedAt = DateTimeOffset.Now };
            using (var meta = new FileStream(staging, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(meta, batch);
                meta.Flush(flushToDisk: true);
            }
            File.Move(staging, Path.Combine(directory, $"{batch.Id}.json"));
            return (batch, workbook);
        }
        catch
        {
            File.Delete(snapshot);
            throw;
        }
        finally
        {
            File.Delete(staging);
        }
    }

    public string SnapshotPath(ConsultationImportBatch batch)
    {
        if (!Guid.TryParseExact(batch.Id, "N", out _))
        {
            throw new InvalidDataException("导入批次编号无效。");
        }
        return Path.Combine(directory, $"{batch.Id}.xlsx");
    }
}
