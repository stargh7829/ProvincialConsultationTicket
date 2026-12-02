using System.Text.Json;

namespace TechSupportBatchSubmitter.Core.Consultation;

public sealed record ConsultationOption(string Code, string Label);

public sealed record ConsultationModule(
    string Code,
    string Label,
    IReadOnlyList<ConsultationOption> Items);

public sealed class EmploymentConsultationCatalog
{
    private const string Resource = "TechSupportBatchSubmitter.Core.Consultation.employment-catalog.json";

    private EmploymentConsultationCatalog(CatalogData data)
    {
        Application = data.Application;
        Modules = data.Modules.ToDictionary(module => module.Label, StringComparer.Ordinal);
        ProblemTypes = data.ProblemTypes.ToDictionary(option => option.Label, StringComparer.Ordinal);
    }

    public static EmploymentConsultationCatalog Current { get; } = Load();

    public ConsultationOption Application { get; }
    public IReadOnlyDictionary<string, ConsultationModule> Modules { get; }
    public IReadOnlyDictionary<string, ConsultationOption> ProblemTypes { get; }

    private static EmploymentConsultationCatalog Load()
    {
        using var stream = typeof(EmploymentConsultationCatalog).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException("缺少就业应用选项字典。");
        var data = JsonSerializer.Deserialize<CatalogData>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("就业应用选项字典无法读取。");

        return new EmploymentConsultationCatalog(data);
    }

    private sealed record CatalogData(
        ConsultationOption Application,
        ConsultationModule[] Modules,
        ConsultationOption[] ProblemTypes);
}
