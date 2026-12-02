using System.Security.Cryptography;
using System.Text.Json;

namespace TechSupportBatchSubmitter.Core.Consultation;

public enum ConsultationStage
{
    Create,
    Handle
}

public sealed record ManualConsultationSubmission(
    string AttemptId,
    ConsultationStage Stage,
    int ExcelRow,
    string DraftKey,
    string? OrderNumber,
    Uri Source,
    DateTimeOffset ExpiresAt)
{
    public static string DraftKeyFor(ConsultationDraft draft) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            draft.Application.Code,
            ModuleCode = draft.Module.Code,
            ItemCode = draft.Item?.Code,
            ProblemTypeCode = draft.ProblemType.Code,
            draft.Title,
            Description = draft.Description.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
        })));

    public static ManualConsultationSubmission Prepare(
        ConsultationStage stage,
        ConsultationWorkbookRow row,
        string? orderNumber,
        Uri source,
        DateTimeOffset now,
        string? handlingId = null)
    {
        var draft = row.Draft ?? throw new InvalidOperationException("请先选中校验通过的工单。");
        if (stage == ConsultationStage.Handle &&
            (orderNumber is null || !ProvincialConsultationRoutes.IsOrderNumber(orderNumber) ||
             !ProvincialConsultationRoutes.IsHandlingId(handlingId)))
        {
            throw new InvalidOperationException("审核授权需要同一条待办的工单编号和办理标识。");
        }
        var expectedPath = stage == ConsultationStage.Create
            ? ProvincialConsultationRoutes.Add
            : ProvincialConsultationRoutes.Pending(handlingId!);

        if (!ProvincialConsultationRoutes.IsPlatform(source) || source.AbsolutePath != expectedPath)
        {
            throw new InvalidOperationException("请从工具打开对应省平台表单，再授权这一条。");
        }

        return new(
            Guid.NewGuid().ToString("N"),
            stage,
            row.RowNumber,
            DraftKeyFor(draft),
            orderNumber,
            source,
            now.AddMinutes(5));
    }
}

public sealed class ManualConsultationGate
{
    private ManualConsultationSubmission? _ready;

    public void Arm(ManualConsultationSubmission attempt) => _ready = attempt;

    public void Clear() => _ready = null;

    public bool IsArmedFor(Uri source, ConsultationStage stage, DateTimeOffset now) =>
        _ready is { } ready && ready.Source == source && ready.Stage == stage && now < ready.ExpiresAt;

    public ManualConsultationSubmission? Take(Uri destination, string method, Uri source, DateTimeOffset now)
    {
        if (!ProvincialConsultationRoutes.IsSubmissionRequest(destination, method) ||
            _ready is not { } ready)
        {
            return null;
        }

        Clear();
        return ready.Source == source && now < ready.ExpiresAt ? ready : null;
    }
}

public sealed record ConsultationSubmissionReceipt(
    int HttpStatus,
    string? PlatformCode,
    string? OrderNumber,
    string Result)
{
    public static ConsultationSubmissionReceipt FromResponse(
        int httpStatus,
        string? json,
        string? expectedOrderNumber)
    {
        string? code = null;
        string? number = expectedOrderNumber;
        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                using var parsed = JsonDocument.Parse(json);
                if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = parsed.RootElement;
                    if (root.TryGetProperty("code", out var codeValue))
                    {
                        var reported = codeValue.ToString();
                        if (reported.Length <= 8 && reported.All(ch => char.IsAsciiDigit(ch) || ch == '-'))
                        {
                            code = reported;
                        }
                    }

                    number ??= ReadOrderNumber(root);
                    if (number is null && root.TryGetProperty("data", out var data))
                    {
                        number = data.ValueKind == JsonValueKind.Object ? ReadOrderNumber(data) : AsOrderNumber(data);
                    }
                }
            }
            catch (JsonException)
            {
                // Retain an inconclusive response without saving the original response body.
            }
        }

        var result = httpStatus is >= 200 and < 300 && code == "0"
            ? "平台返回成功，待详情核验"
            : "回执未确认，待核验";
        return new(httpStatus, code, number, result);
    }

    private static string? ReadOrderNumber(JsonElement value) =>
        value.TryGetProperty("workOrderCode", out var number) ? AsOrderNumber(number) : null;

    private static string? AsOrderNumber(JsonElement value)
    {
        var text = value.ToString();
        return ProvincialConsultationRoutes.IsOrderNumber(text) ? text : null;
    }
}
