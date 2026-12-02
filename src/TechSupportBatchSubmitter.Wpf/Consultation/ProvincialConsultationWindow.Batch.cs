using System.Diagnostics;
using System.Windows;
using TechSupportBatchSubmitter.Core.Consultation;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

public partial class ProvincialConsultationWindow
{
    private async void CreateBatch_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_sender, batch: true, token => RunBatchAsync(_sender, token));

    private async void HandleBatch_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_handler, batch: true, token => RunBatchAsync(_handler, token));

    private void StopBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_batch is not { } batch) return;
        batch.Stop.Cancel();
        StopBatchButton.IsEnabled = false;
        StatusText.Text = _inFlight is null ? "正在停止批次…" : "正在核验已发出的工单，核验后停止。";
    }

    private async Task<string> RunBatchAsync(RoleSession role, CancellationToken token)
    {
        ClearPreparation();
        RequireNoInFlightOrder();
        var active = await CheckIdentityAsync(role, token);
        var import = _importBatch ?? throw new InvalidOperationException("请先导入 Excel 或选择导入批次。");
        var creating = role == _sender;
        var candidates = _items.Where(item => item.CanAct && !item.IsOtherBatch &&
                (creating ? item.Progress is null : item.Progress?.State == ConsultationProgressState.ReadyToHandle))
            .OrderBy(item => item.RowNumber).ToArray();
        if (candidates.Length == 0)
        {
            throw new InvalidOperationException(creating
                ? "当前批次没有校验通过的待发起工单。" : "当前批次没有已转办、待审核的工单。");
        }

        var handler = active;
        if (creating)
        {
            if (await GetRecipientAsync(active, token) is not { } recipient)
            {
                return "请选择转办人后再提交。";
            }
            handler = recipient;
        }

        var items = creating ? candidates : candidates.Where(item => item.Progress?.HandlerId == handler.Id).ToArray();
        if (items.Length == 0)
        {
            throw new InvalidOperationException("当前批次中没有分配给当前处理账号的待审核工单。");
        }

        var operation = creating ? "提交并转办" : "审核";
        var count = items.Length;
        var dialog = new CuteDialog(creating ? "确认全部提交并转办" : "确认全部审核",
            $"{import.DisplayName}\n\n"
            + (creating ? $"发起账号  {active.Name}\n转办给  {handler.DisplayName}\n" : $"处理账号  {handler.Name}\n")
            + $"将按 Excel 行顺序{operation} {count} 条，每条间隔至少 {BatchInterval.TotalSeconds:0} 秒。"
            + $"\n其余 {_items.Count - count} 条保持当前状态。", showCancel: true) { Owner = this };
        if (dialog.ShowDialog() != true) return $"已取消批量{operation}。";

        using var stop = new CancellationTokenSource();
        var batch = new BatchRun(Guid.NewGuid().ToString("N"), stop);
        _batch = batch;
        StopBatchButton.IsEnabled = true;
        StopBatchButton.Visibility = Visibility.Visible;
        SenderWebView.IsEnabled = HandlerWebView.IsEnabled = false;
        var completed = 0;
        var currentRow = items[0].RowNumber;
        string? orderNumber = null;
        long? lastRequest = null;
        var outcome = "未完成";
        var phase = "记录批次";
        ConsultationSubmissionReceipt? currentReceipt = null;
        try
        {
            _audit.Write("启动批量工单", new { batchId = batch.Id, importId = import.Id, stage = role.Stage.ToString(),
                rows = count, intervalSeconds = BatchInterval.TotalSeconds });
            foreach (var item in items)
            {
                stop.Token.ThrowIfCancellationRequested();
                currentRow = item.RowNumber;
                orderNumber = item.Number;
                currentReceipt = null;
                OrdersGrid.SelectedItem = item;
                OrdersGrid.ScrollIntoView(item);
                StatusText.Text = $"正在{operation} {completed + 1}/{count}，Excel 第 {currentRow} 行。";

                var remaining = lastRequest is { } last
                    ? BatchInterval - Stopwatch.GetElapsedTime(last) : TimeSpan.Zero;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, stop.Token);
                }
                token.ThrowIfCancellationRequested();
                stop.Token.ThrowIfCancellationRequested();
                phase = "核验登录身份";
                if ((await CheckIdentityAsync(role, token)).Id != active.Id)
                {
                    throw new InvalidOperationException($"{role.Label}已变化，请重新核对批次。");
                }
                var senderId = creating ? active.Id : item.Progress!.SenderId;
                phase = "核对网页表单";
                var form = await PrepareFormAsync(role, item, senderId, handler, batch.Id, token);
                token.ThrowIfCancellationRequested();
                stop.Token.ThrowIfCancellationRequested();
                phase = "放行平台请求";
                var waiter = new TaskCompletionSource<ConsultationSubmissionReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
                batch.Receipt = waiter;
                var order = PrepareOrder(role, item, senderId, handler, form, batch.Id);
                try
                {
                    await role.Browser.RunBatchConfirmationAsync(form.Key, form.HandlingId, token);
                }
                catch (InvalidOperationException) when (item.Progress?.AttemptId == order.Attempt.AttemptId)
                {
                    // The page may navigate as soon as the platform accepts the request.
                }

                phase = "等待平台回执";
                currentReceipt = await waiter.Task.WaitAsync(ResponseWindow, token);
                lastRequest = _inFlightSince;
                phase = "核对平台回执";
                if (currentReceipt.HttpStatus is < 200 or >= 300 || currentReceipt.PlatformCode != "0")
                {
                    throw new InvalidOperationException("平台回执未确认，请先核验这一条。");
                }
                phase = "回读核验";
                var message = await ReconcileReceiptAsync(order, currentReceipt, token);
                var expected = creating ? ConsultationProgressState.ReadyToHandle : ConsultationProgressState.Handled;
                if (item.Progress?.State != expected)
                {
                    throw new InvalidOperationException(message);
                }
                completed++;
            }
            outcome = "完成";
            return $"{operation}完成，已核验 {completed}/{count} 条。";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            outcome = "用户停止";
            return $"批量{operation}已停止，已核验 {completed}/{count} 条。";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            outcome = error is TimeoutException ? "回执超时" : "待核对";
            var detail = error is TimeoutException ? "等待回执超时，请核验该行结果。" : DescribeOrderError(error);
            if (!creating && phase == "回读核验")
            {
                detail = $"平台已返回该行办理成功，正在等待详情核验。请用「核验所选工单」重新查询。\n{detail}";
            }
            return ShowOrderIssue("批次已停止",
                $"批量{operation}停在 Excel 第 {currentRow} 行，已核验 {completed}/{count} 条。\n{detail}",
                "批量工单中断", new { batchId = batch.Id, importId = import.Id, stage = role.Stage.ToString(),
                    excelRow = currentRow, orderNumber, completed, rows = count, phase, detail, errorType = error.GetType().Name,
                    httpStatus = currentReceipt?.HttpStatus ?? (error as PendingAccessDeniedException)?.HttpStatus,
                    platformCode = currentReceipt?.PlatformCode ?? (error as PendingAccessDeniedException)?.PlatformCode });
        }
        finally
        {
            _batch = null;
            ClearPreparation();
            SenderWebView.IsEnabled = HandlerWebView.IsEnabled = true;
            StopBatchButton.Visibility = Visibility.Collapsed;
            var finish = LogOrderIssue("结束批量工单", new { batchId = batch.Id, importId = import.Id,
                stage = role.Stage.ToString(), completed, rows = count, excelRow = currentRow, outcome }, "");
            if (finish.Length > 0 && !_closed)
            {
                new CuteDialog("日志写入失败", "本机无法保存批次结束记录，请查看当前工单状态。",
                    showCancel: false) { Owner = this }.ShowDialog();
            }
        }
    }

    private sealed class BatchRun(string id, CancellationTokenSource stop)
    {
        public string Id { get; } = id;
        public CancellationTokenSource Stop { get; } = stop;
        public TaskCompletionSource<ConsultationSubmissionReceipt>? Receipt { get; set; }
    }
}
