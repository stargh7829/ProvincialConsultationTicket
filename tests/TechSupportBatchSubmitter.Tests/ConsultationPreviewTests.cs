using ClosedXML.Excel;
using TechSupportBatchSubmitter.Core.Consultation;

namespace TechSupportBatchSubmitter.Tests;

public sealed class ConsultationPreviewTests
{
    private static readonly ConsultationInput ValidInput = new(
        "浙江省就业省集中系统", "重点群体帮扶", "治理端（浙政钉和人社一体化）",
        "系统bug", "受理页面报错", "页面弹出错误提示。", "同意处理");

    [Fact]
    public void ImportResolvesPlatformCodesAndKeepsRemarkForHandling()
    {
        var result = new ConsultationInputValidator().Validate(2, ValidInput);

        var draft = Assert.IsType<ConsultationDraft>(result.Draft);
        Assert.Equal("jy", draft.Application.Code);
        Assert.Equal("zdqtbf", draft.Module.Code);
        Assert.Equal("zdqtbf_2", draft.Item?.Code);
        Assert.Equal("101", draft.ProblemType.Code);
        Assert.Equal(ValidInput.Remark, draft.Remark);
    }

    [Fact]
    public void ImportedOptionsMustMatchTheSelectedModuleAndExactPlatformText()
    {
        var result = new ConsultationInputValidator().Validate(2, ValidInput with
        {
            Module = "公益性岗位",
            ProblemType = "系统BUG"
        });

        Assert.Null(result.Draft);
        Assert.Contains(result.Errors, error => error.Contains("所属事项"));
        Assert.Contains(result.Errors, error => error.Contains("问题类型"));
    }

    [Fact]
    public void FreeTextUsesPlatformLimitsAndKeepsOptionalFieldsOptional()
    {
        var validator = new ConsultationInputValidator();
        var valid = validator.Validate(2, ValidInput with { Item = "", Remark = "" });
        Assert.NotNull(valid.Draft);
        Assert.Null(valid.Draft.Item);
        Assert.Empty(valid.Draft.Remark);

        var invalid = validator.Validate(3, ValidInput with
        {
            Title = "第一行\n第二行",
            Description = "　 \r\n",
            Remark = new string('文', 1001)
        });

        Assert.Null(invalid.Draft);
        Assert.Equal(3, invalid.Errors.Count);
    }

    [Fact]
    public void WorkbookReaderSkipsHiddenDictionaryAndEmptyRowsAndReportsFormulaCells()
    {
        const string workspaceVariable = "CONSULTATION_TEST_WORK";
        var workDirectory = Environment.GetEnvironmentVariable(workspaceVariable) ??
            Path.Combine(AppContext.BaseDirectory, "consultation-test-files");
        Directory.CreateDirectory(workDirectory);
        var path = Path.Combine(workDirectory, $"{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var workbook = new XLWorkbook())
            {
                var sheet = workbook.AddWorksheet("工单录入");
                sheet.Cell("A1").InsertData(new[]
                {
                    new[] { "应用类型", "模块", "所属事项", "问题类型", "工单标题", "问题描述", "备注（回答）" }
                });
                var data = new[] { ValidInput.Application, ValidInput.Module, ValidInput.Item,
                    ValidInput.ProblemType, ValidInput.Title, ValidInput.Description, ValidInput.Remark };
                sheet.Cell("A2").InsertData(new[] { data });
                sheet.Cell("A4").InsertData(new[] { data });
                sheet.Cell("A4").FormulaA1 = "=\"省平台\"";
                workbook.AddWorksheet("选项字典").Visibility = XLWorksheetVisibility.Hidden;
                workbook.SaveAs(path);
            }

            var result = new ConsultationWorkbookReader().Read(path);
            Assert.Equal("工单录入", result.SheetName);
            Assert.Equal(2, result.Rows.Count);
            Assert.Equal(2, result.Rows[0].RowNumber);
            Assert.NotNull(result.Rows[0].Draft);
            Assert.Equal(4, result.Rows[1].RowNumber);
            Assert.Equal(ValidInput.Remark, result.Rows[1].Input.Remark);
            Assert.Contains("应用类型请填写文字值。", result.Rows[1].Errors);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ProvincialPreviewAllowsOnlyLoginAndVerifiedReadOperationsToPost()
    {
        var list = ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.List);
        var login = ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.Login);
        var submit = ProvincialConsultationRoutes.Address(
            ProvincialConsultationRoutes.Orders + "/submitWorkOrderAndInvite");

        Assert.True(ProvincialConsultationRoutes.AllowsRequest(list, "POST"));
        Assert.True(ProvincialConsultationRoutes.AllowsRequest(login, "POST"));
        Assert.False(ProvincialConsultationRoutes.AllowsRequest(submit, "POST"));
        Assert.False(ProvincialConsultationRoutes.AllowsRequest(submit, "GET"));
        Assert.False(ProvincialConsultationRoutes.AllowsRequest(
            ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.Orders + "/saveWorkOrderAndInvite"), "POST"));
        Assert.False(ProvincialConsultationRoutes.AllowsRequest(
            new Uri("https://example.invalid/yw/login"), "POST"));
        Assert.False(ProvincialConsultationRoutes.IsOrderNumber("123456789012３"));
        const string handlingId = "12345678901234567890123456789012";
        var pending = ProvincialConsultationRoutes.Pending(handlingId);
        Assert.Equal($"/yw/mould/workOrderOutNew/toInvite/{handlingId}", pending);
        Assert.True(ProvincialConsultationRoutes.AllowsRequest(ProvincialConsultationRoutes.Address(pending), "GET"));
        Assert.False(ProvincialConsultationRoutes.AllowsRequest(
            ProvincialConsultationRoutes.Address("/yw/mould/workOrderOutNew/toInvite/2026112700001"), "GET"));
        Assert.Throws<ArgumentException>(() => ProvincialConsultationRoutes.Pending("2026112700001"));
    }

    [Fact]
    public void HandlingAuthorizationUsesInternalRouteAndKeepsBusinessOrderNumber()
    {
        const string handlingId = "11000000000000000000000000000001";
        const string businessNumber = "2026112700001";
        var source = ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.Pending(handlingId));
        var row = new ConsultationInputValidator().Validate(2, ValidInput);
        var now = DateTimeOffset.UtcNow;
        var authorization = ManualConsultationSubmission.Prepare(ConsultationStage.Handle, row, businessNumber,
            source, now, handlingId);
        Assert.Equal(businessNumber, authorization.OrderNumber);
        Assert.Equal(source, authorization.Source);
        Assert.Throws<InvalidOperationException>(() => ManualConsultationSubmission.Prepare(
            ConsultationStage.Handle, row, businessNumber, source, now, businessNumber));
        var other = ProvincialConsultationRoutes.Address(
            ProvincialConsultationRoutes.Pending("11000000000000000000000000000002"));
        Assert.Throws<InvalidOperationException>(() => ManualConsultationSubmission.Prepare(
            ConsultationStage.Handle, row, businessNumber, other, now, handlingId));
    }

    [Fact]
    public void BusinessWorkbookSpellingMapsToTheSameVerifiedOption()
    {
        var result = new ConsultationInputValidator().Validate(3,
            ValidInput with { Item = "治理端(浙政钉和人社一体化)" });

        var draft = Assert.IsType<ConsultationDraft>(result.Draft);
        Assert.Equal("zdqtbf_2", draft.Item?.Code);
        Assert.Equal("治理端（浙政钉和人社一体化）", draft.Item?.Label);
        Assert.Contains("已匹配平台事项写法", result.ValidationText);
    }

    [Fact]
    public void ManualAuthorizationIsBoundToOnePageAndCanOnlyBeUsedOnce()
    {
        var row = new ConsultationInputValidator().Validate(2, ValidInput);
        var now = DateTimeOffset.UtcNow;
        var source = ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.Add);
        var submit = ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.Submit);
        var other = ProvincialConsultationRoutes.Address(ProvincialConsultationRoutes.Dashboard);
        var authorization = ManualConsultationSubmission.Prepare(ConsultationStage.Create, row, null, source, now);
        var gate = new ManualConsultationGate();

        Assert.Null(gate.Take(submit, "POST", source, now));
        gate.Arm(authorization);
        Assert.Null(gate.Take(submit, "POST", other, now));
        gate.Arm(authorization);
        Assert.Null(gate.Take(submit, "POST", source, now.AddMinutes(6)));
        gate.Arm(authorization);
        Assert.Null(gate.Take(submit, "GET", source, now));
        Assert.Equal(authorization, gate.Take(submit, "POST", source, now));
        Assert.Null(gate.Take(submit, "POST", source, now));

        Assert.Throws<InvalidOperationException>(() =>
            ManualConsultationSubmission.Prepare(ConsultationStage.Create, row, null, other, now));
    }

    [Fact]
    public void ReceiptTreatsPlatformAcknowledgementAsAwaitingVerification()
    {
        var ok = ConsultationSubmissionReceipt.FromResponse(200,
            """{"code":0,"data":{"workOrderCode":"2026112700001"}}""", null);
        Assert.Equal("2026112700001", ok.OrderNumber);
        Assert.Equal("平台返回成功，待详情核验", ok.Result);

        var uncertain = ConsultationSubmissionReceipt.FromResponse(200, "<html>登录</html>", null);
        Assert.Null(uncertain.OrderNumber);
        Assert.Equal("回执未确认，待核验", uncertain.Result);
    }

    [Fact]
    public async Task JournalClaimsOneWritePerRowAndRecoversProgressByWorkbook()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "consultation-test-files", Guid.NewGuid().ToString("N"));
        var workbook = Path.Combine(directory, "test.xlsx");
        var validator = new ConsultationInputValidator();
        var key = ManualConsultationSubmission.DraftKeyFor(validator.Validate(2, ValidInput).Draft!);
        var revisedRemark = validator.Validate(9, ValidInput with { Remark = "复核通过" }).Draft!;
        Assert.Equal(key, ManualConsultationSubmission.DraftKeyFor(revisedRemark));
        const string number = "2026112700001";
        var proposed = new ConsultationProgress(ConsultationProgressState.CreateUnverified,
            null, "1", "2", "attempt-1", []);
        var competing = proposed with { AttemptId = "attempt-2" };
        try
        {
            var firstWindow = new ConsultationProgressStore(directory);
            var secondWindow = new ConsultationProgressStore(directory);
            var claims = await Task.WhenAll(
                Task.Run(() => firstWindow.TryChange(workbook, key, null, proposed)),
                Task.Run(() => secondWindow.TryChange(workbook, key, null, competing)));
            Assert.Single(claims, allowed => allowed);
            var pending = firstWindow.Read(workbook)[key];
            var ready = pending with { State = ConsultationProgressState.ReadyToHandle, Number = number };
            Assert.True(secondWindow.TryChange(workbook, key, pending, ready));
            Assert.False(firstWindow.TryChange(workbook, key, pending, proposed));
            Assert.Equal(number, firstWindow.Read(workbook)[key].Number);
            Assert.Empty(firstWindow.Read(Path.Combine(directory, "other.xlsx")));
            firstWindow.SetLastWorkbook(workbook);
            Assert.Equal(workbook, secondWindow.LastWorkbook());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ImportsListNewestFirstAndKeepTheirOwnWorkbookSnapshot()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "consultation-test-files", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "同名工单.xlsx");
        var imports = new ConsultationImportStore(Path.Combine(directory, "imports"));
        var reader = new ConsultationWorkbookReader();

        void Save(string title)
        {
            using var workbook = new XLWorkbook();
            var sheet = workbook.AddWorksheet("工单录入");
            sheet.Cell("A1").InsertData(new[]
            {
                new[] { "应用类型", "模块", "所属事项", "问题类型", "工单标题", "问题描述", "备注" },
                new[] { ValidInput.Application, ValidInput.Module, ValidInput.Item, ValidInput.ProblemType,
                    title, ValidInput.Description, ValidInput.Remark }
            });
            workbook.SaveAs(source);
        }

        try
        {
            Save("较早导入的工单");
            var (earlier, earlierWorkbook) = imports.Add(source, reader, CancellationToken.None);
            Save("最近导入的工单");
            var (latest, latestWorkbook) = imports.Add(source, reader, CancellationToken.None);
            File.Delete(source);

            var restored = new ConsultationImportStore(Path.Combine(directory, "imports")).List();
            Assert.Equal(new[] { latest.Id, earlier.Id }, restored.Select(batch => batch.Id));
            Assert.All(restored, batch => Assert.StartsWith("同名工单.xlsx", batch.DisplayName));
            Assert.Equal(earlierWorkbook.Rows[0].Draft, reader.Read(imports.SnapshotPath(restored[1])).Rows[0].Draft);
            Assert.Equal(latestWorkbook.Rows[0].Draft, reader.Read(imports.SnapshotPath(restored[0])).Rows[0].Draft);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
