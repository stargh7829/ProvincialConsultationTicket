using ClosedXML.Excel;

namespace TechSupportBatchSubmitter.Core.Consultation;

public sealed record ConsultationWorkbook(string SheetName, IReadOnlyList<ConsultationWorkbookRow> Rows);

public sealed class ConsultationWorkbookReader
{
    private static readonly string[] Headers =
        ["应用类型", "模块", "所属事项", "问题类型", "工单标题", "问题描述", "备注"];

    private readonly ConsultationInputValidator _validator = new();

    public ConsultationWorkbook Read(string path, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("请选择 .xlsx 格式的咨询工单录入模板。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var workbook = new XLWorkbook(stream);
        var matching = workbook.Worksheets
            .Where(sheet => sheet.Visibility == XLWorksheetVisibility.Visible)
            .Select(sheet => new
            {
                Sheet = sheet,
                Columns = Headers.Select(header => sheet.Row(1).CellsUsed()
                    .Where(cell => !cell.HasFormula && MatchesHeader(cell.GetString().Trim(), header))
                    .Select(cell => cell.Address.ColumnNumber)
                    .ToArray()).ToArray()
            })
            .Where(entry => entry.Columns.All(columns => columns.Length > 0))
            .ToArray();
        if (matching.Length != 1)
        {
            throw new InvalidDataException(matching.Length == 0
                ? $"首行须包含完整的七列表头：{string.Join("、", Headers)}。"
                : "多个可见工作表包含工单表头，请保留本批次唯一录入页。");
        }

        var worksheet = matching[0].Sheet;
        var columnGroups = matching[0].Columns;
        if (columnGroups.Any(columns => columns.Length != 1))
        {
            throw new InvalidDataException("录入页有重复表头，请为每个字段保留一列。");
        }

        var columns = columnGroups.Select(group => group[0]).ToArray();
        var rows = new List<ConsultationWorkbookRow>();
        foreach (var usedRow in worksheet.RowsUsed(XLCellsUsedOptions.Contents).SkipWhile(row => row.RowNumber() <= 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cells = columns.Select(usedRow.Cell).ToArray();
            if (cells.All(cell => !cell.HasFormula && cell.IsEmpty(XLCellsUsedOptions.Contents)))
            {
                continue;
            }

            var errors = new List<string>();
            var values = new string[cells.Length];
            for (var index = 0; index < cells.Length; index++)
            {
                var cell = cells[index];
                if (cell.HasFormula || cell.DataType is not (XLDataType.Text or XLDataType.Blank))
                {
                    errors.Add($"{Headers[index]}请填写文字值。");
                    values[index] = cell.HasFormula ? "" : cell.GetString();
                    continue;
                }

                values[index] = cell.GetString();
            }

            var input = new ConsultationInput(values[0], values[1], values[2], values[3],
                values[4], values[5], values[6]);
            rows.Add(_validator.Validate(usedRow.RowNumber(), input, errors));
        }

        return new ConsultationWorkbook(worksheet.Name, rows.AsReadOnly());
    }

    private static bool MatchesHeader(string cell, string header) =>
        cell == header || header == "备注" && cell == "备注（回答）";
}
