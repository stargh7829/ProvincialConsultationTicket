namespace TechSupportBatchSubmitter.Core.Consultation;

public sealed record ConsultationInput(
    string Application,
    string Module,
    string Item,
    string ProblemType,
    string Title,
    string Description,
    string Remark);

public sealed record ConsultationDraft(
    ConsultationOption Application,
    ConsultationOption Module,
    ConsultationOption? Item,
    ConsultationOption ProblemType,
    string Title,
    string Description,
    string Remark)
{

    public bool MayRequireBusinessConfirmation => ProblemType.Code is "107" or "jy-sjkkk";
}

public sealed record ConsultationWorkbookRow(
    int RowNumber,
    ConsultationInput Input,
    ConsultationDraft? Draft,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Draft is not null;
    public string ValidationText => Draft is null ? string.Join("；", Errors) :
        Draft.Item is { } option && option.Label != Input.Item ? "通过（已匹配平台事项写法）" : "通过";
}

public sealed class ConsultationInputValidator
{
    private readonly EmploymentConsultationCatalog _catalog;

    public ConsultationInputValidator(EmploymentConsultationCatalog? catalog = null)
    {
        _catalog = catalog ?? EmploymentConsultationCatalog.Current;
    }

    public ConsultationWorkbookRow Validate(
        int rowNumber,
        ConsultationInput input,
        IReadOnlyList<string>? cellErrors = null)
    {
        var errors = cellErrors?.ToList() ?? [];
        var correctApplication = string.Equals(input.Application, _catalog.Application.Label, StringComparison.Ordinal);
        if (!correctApplication)
        {
            errors.Add($"应用类型请选择「{_catalog.Application.Label}」。");
        }

        var module = _catalog.Modules.GetValueOrDefault(input.Module);
        if (module is null)
        {
            errors.Add("模块必须与平台选项文字一致。");
        }

        ConsultationOption? item = null;
        if (input.Item.Length > 0 && module is not null)
        {
            var itemLabel = module.Code == "zdqtbf" && input.Item == "治理端(浙政钉和人社一体化)"
                ? "治理端（浙政钉和人社一体化）"
                : input.Item;
            item = module.Items.FirstOrDefault(option => string.Equals(option.Label, itemLabel, StringComparison.Ordinal));
            if (item is null)
            {
                errors.Add("所属事项必须与所选模块下的平台选项文字一致。");
            }
        }

        var problemType = _catalog.ProblemTypes.GetValueOrDefault(input.ProblemType);
        if (problemType is null)
        {
            errors.Add("问题类型必须与平台选项文字一致。");
        }

        if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 100 ||
            input.Title.Contains('\n') || input.Title.Contains('\r'))
        {
            errors.Add("工单标题须为 1–100 字的单行文字。");
        }

        if (string.IsNullOrWhiteSpace(input.Description) || input.Description.Length > 1000)
        {
            errors.Add("问题描述须填写 1–1000 字。");
        }

        if (input.Remark.Length > 1000)
        {
            errors.Add("备注最多 1000 字。");
        }

        var draft = errors.Count == 0 && module is not null && problemType is not null
            ? new ConsultationDraft(
                _catalog.Application,
                new ConsultationOption(module.Code, module.Label),
                item,
                problemType,
                input.Title,
                input.Description,
                input.Remark)
            : null;
        return new(rowNumber, input, draft, errors.AsReadOnly());
    }
}
