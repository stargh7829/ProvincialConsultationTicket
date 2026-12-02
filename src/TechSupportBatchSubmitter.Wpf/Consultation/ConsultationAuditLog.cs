using System.IO;
using System.Text;
using System.Text.Json;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

internal sealed class ConsultationAuditLog(string? logDirectory = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly UTF8Encoding Utf8 = new(false);

    public string DirectoryPath { get; } = logDirectory ?? Path.Combine(
        Services.ApplicationPaths.RootDirectory, "ProvincialConsultation", "Logs");

    public void Write(string action, object data)
    {
        Directory.CreateDirectory(DirectoryPath);
        var now = DateTimeOffset.Now;
        var path = Path.Combine(DirectoryPath, $"{now:yyyy-MM-dd}.jsonl");
        var line = JsonSerializer.Serialize(new { timestamp = now, action, data }, Json);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using (var writer = new StreamWriter(stream, Utf8, leaveOpen: true))
        {
            writer.WriteLine(line);
        }
        stream.Flush(flushToDisk: true);
    }
}
