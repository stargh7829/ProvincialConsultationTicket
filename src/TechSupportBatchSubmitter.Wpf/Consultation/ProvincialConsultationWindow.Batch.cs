using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using TechSupportBatchSubmitter.Core.Consultation;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

public partial class ProvincialConsultationWindow
{
    private const int MinimumDelaySeconds = 30;
    private const int MaximumDelaySeconds = 60;

    private enum OrderStep
    {
        Login = 1,
        Lookup,
        OpenPage,
        Fill,
        Precheck,
        Submit,
        Receipt,
        CheckReceipt,
        ReadBack
    }

    private const int OrderStepCount = (int)OrderStep.ReadBack;

    private static (string Phase, string Detail) DescribeStep(OrderStep step, bool creating) => step switch
    {
        OrderStep.Login => ("核验登录账号", "读取个人资料和人员目录，确认当前浏览器登录的是绑定账号。"),
        OrderStep.Lookup => creating
            ? ("查询已有工单", "查询工单列表（POST list），记录提交前已有的匹配编号。")
            : ("查询处理账号待办", "查询工单列表（POST list），确认该工单属于当前处理账号。"),
        OrderStep.OpenPage => creating
            ? ("打开工单发起页", "请求发起页面（GET add），等待表单加载。")
            : ("打开工单办理页", "请求办理页面（GET toInvite），等待表单就绪。"),
        OrderStep.Fill => creating
            ? ("填写并核对发起表单", "按 Excel 填写字段，核对发起身份和转办人。")
            : ("填写并核对办理表单", "选择同意、填入该行备注，并核对工单身份和内容。"),
        OrderStep.Precheck => creating
            ? ("核对平台提交确认", "检查发起表单是否通过平台确认前的校验。")
            : ("核对平台办理确认", "执行平台办理预检（POST turnToCheck），核对确认条件。"),
        OrderStep.Submit => ("正在提交", "向省平台发送本条工单（POST submitWorkOrderAndInvite）。"),
        OrderStep.Receipt => ("等待平台回执", "等待同一次提交返回结果。"),
        OrderStep.CheckReceipt => ("核对平台回执", "检查 HTTP 状态和平台返回码。"),
        OrderStep.ReadBack => creating
            ? ("回读核验", "复核账号并查询工单列表，确认新编号和实际转办人。")
            : ("回读核验", "复核账号并读取工单详情（GET viewNew），确认平台流转记录已同意。"),
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };

    private async void Create_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_sender, all: false, token => RunBatchAsync(_sender, all: false, token));

    private async void Handle_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_handler, all: false, token => RunBatchAsync(_handler, all: false, token));

    private async void CreateBatch_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_sender, all: true, token => RunBatchAsync(_sender, all: true, token));

    private async void HandleBatch_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_handler, all: true, token => RunBatchAsync(_handler, all: true, token));

    private void StopBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_batch is not { } batch) return;
        batch.Stop.Cancel();
        StopBatchButton.IsEnabled = false;
        StatusText.Text = _inFlight is null ? "正在停止批次…" : "正在核验已发出的工单，核验后停止。";
    }

    private bool CanProcess(ConsultationWorkItem item, RoleSession role, string? handlerId) =>
        item.CanAct && !item.IsOtherBatch && (role == _sender ? item.Progress is null :
            handlerId is not null && item.Progress is { State: ConsultationProgressState.ReadyToHandle } progress &&
            progress.HandlerId == handlerId);

    private async Task<string> RunBatchAsync(RoleSession role, bool all, CancellationToken token)
    {
        ClearPreparation();
        RequireNoInFlightOrder();
        var import = _importBatch ?? throw new InvalidOperationException("请先导入 Excel 或选择导入批次。");
        var creating = role == _sender;
        var checkedRows = _items.Where(item => item.IsChecked).ToHashSet();
        if (!all && checkedRows.Count == 0)
        {
            throw new InvalidOperationException("请先勾选要操作的工单。");
        }

        StatusText.Text = $"正在核验{role.Label}的登录状态…";
        var active = await CheckIdentityAsync(role, token);
        var items = _items.Where(item => (all || checkedRows.Contains(item)) &&
                CanProcess(item, role, active.Id)).OrderBy(item => item.RowNumber).ToArray();
        if (!all && items.Length != checkedRows.Count)
        {
            throw new InvalidOperationException("所勾选工单的状态或处理账号已变化，请重新勾选。");
        }
        if (items.Length == 0)
        {
            throw new InvalidOperationException(creating
                ? "当前批次没有校验通过的待发起工单。" : "当前批次没有分给当前账号的待审核工单。");
        }

        var handler = active;
        if (creating)
        {
            StatusText.Text = "正在核对转办人…";
            if (await GetRecipientAsync(active, token) is not { } recipient)
            {
                return "请选择转办人后再提交。";
            }
            handler = recipient;
        }

        var operation = creating ? "提交并转办" : "审核";
        var count = items.Length;
        var dialog = new CuteDialog($"确认{(all ? "全部" : "所选")}{operation}",
            $"{import.DisplayName}\n\n"
            + (creating ? $"发起账号  {active.Name}\n转办给  {handler.DisplayName}\n" : $"处理账号  {handler.Name}\n")
            + $"确认后将按 Excel 行顺序自动{operation} {count} 条。"
            + (count > 1 ? "\n每条核验后随机等待 30–60 秒再开始下一条。" : "")
            + $"\n其余 {_items.Count - count} 条保持当前状态。", showCancel: true) { Owner = this };
        if (dialog.ShowDialog() != true) return $"已取消批量{operation}。";

        using var stop = new CancellationTokenSource();
        using var beforeWrite = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        var batch = new BatchRun(Guid.NewGuid().ToString("N"), stop);
        _batch = batch;
        StopBatchButton.IsEnabled = true;
        StopBatchButton.Visibility = Visibility.Visible;
        SenderWebView.IsEnabled = HandlerWebView.IsEnabled = false;
        BatchProgressBar.Maximum = count;
        BatchProgressBar.Value = 0;
        OrderProgressBar.Maximum = OrderStepCount;
        OrderProgressBar.Value = 0;
        BatchProgressPanel.Visibility = Visibility.Visible;
        BatchProgressText.Text = $"{operation} · 已核验 0/{count} 条";
        var completed = 0;
        var currentRow = items[0].RowNumber;
        string? orderNumber = null;
        var outcome = "未完成";
        var phase = "记录批次";
        OrderStep? activeStep = null;
        var phaseStart = Stopwatch.GetTimestamp();
        int? pauseSeconds = null;
        void ShowProgress()
        {
            if (_closed || stop.IsCancellationRequested) return;
            var elapsed = (int)Stopwatch.GetElapsedTime(phaseStart).TotalSeconds;
            var detail = pauseSeconds is { } delay
                ? $"下一条将在约 {Math.Max(0, delay - elapsed)} 秒后开始"
                : $"当前步骤已用 {elapsed} 秒";
            StatusText.Text = detail;
        }
        void EnterStep(OrderStep step)
        {
            var (name, description) = DescribeStep(step, creating);
            activeStep = step;
            phase = name;
            pauseSeconds = null;
            phaseStart = Stopwatch.GetTimestamp();
            OrderProgressBar.Value = (int)step - 1;
            OrderProgressText.Text = $"Excel 第 {currentRow} 行 · 第 {(int)step}/{OrderStepCount} 步 · {name}。{description}";
            _audit.Write("工单操作阶段", new { batchId = batch.Id, excelRow = currentRow, stage = role.Stage.ToString(),
                step = (int)step, totalSteps = OrderStepCount, phase });
            ShowProgress();
        }
        var progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        progressTimer.Tick += (_, _) => ShowProgress();
        ConsultationSubmissionReceipt? currentReceipt = null;
        try
        {
            progressTimer.Start();
            _audit.Write("启动批量工单", new { batchId = batch.Id, importId = import.Id, stage = role.Stage.ToString(),
                rows = count, scope = all ? "all" : "checked", minimumDelaySeconds = MinimumDelaySeconds,
                maximumDelaySeconds = MaximumDelaySeconds });
            foreach (var item in items)
            {
                stop.Token.ThrowIfCancellationRequested();
                currentRow = item.RowNumber;
                orderNumber = item.Number;
                currentReceipt = null;
                OrdersGrid.SelectedItem = item;
                OrdersGrid.ScrollIntoView(item);
                if (completed > 0)
                {
                    var delay = Random.Shared.Next(MinimumDelaySeconds, MaximumDelaySeconds + 1);
                    activeStep = null;
                    phase = "等待下一条";
                    pauseSeconds = delay;
                    phaseStart = Stopwatch.GetTimestamp();
                    OrderProgressBar.Value = 0;
                    OrderProgressText.Text = $"Excel 第 {currentRow} 行 · 等待开始";
                    ShowProgress();
                    _audit.Write("等待下一条工单", new { batchId = batch.Id, excelRow = currentRow, delaySeconds = delay });
                    await Task.Delay(TimeSpan.FromSeconds(delay), beforeWrite.Token);
                }
                beforeWrite.Token.ThrowIfCancellationRequested();
                EnterStep(OrderStep.Login);
                if ((await CheckIdentityAsync(role, beforeWrite.Token)).Id != active.Id)
                {
                    throw new InvalidOperationException($"{role.Label}已变化，请重新核对批次。");
                }
                var senderId = creating ? active.Id : item.Progress!.SenderId;
                var form = await PrepareFormAsync(role, item, senderId, handler, batch.Id, beforeWrite.Token,
                    EnterStep);
                beforeWrite.Token.ThrowIfCancellationRequested();
                EnterStep(OrderStep.Submit);
                var waiter = new TaskCompletionSource<ConsultationSubmissionReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
                batch.Receipt = waiter;
                var order = PrepareOrder(role, item, senderId, handler, form, batch.Id);
                try
                {
                    await role.Browser.RunBatchConfirmationAsync(form.Key, form.HandlingId, token);
                }
                catch (Exception error) when ((error is InvalidOperationException or TimeoutException) &&
                    item.Progress?.AttemptId == order.Attempt.AttemptId)
                {
                    // The page may navigate as soon as the platform accepts the request.
                }

                EnterStep(OrderStep.Receipt);
                var elapsed = _inFlight == order ? Stopwatch.GetElapsedTime(_inFlightSince) : TimeSpan.Zero;
                var remaining = ResponseWindow - elapsed;
                currentReceipt = await waiter.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, token);
                EnterStep(OrderStep.CheckReceipt);
                if (currentReceipt.HttpStatus is < 200 or >= 300 || currentReceipt.PlatformCode != "0")
                {
                    throw new InvalidOperationException("平台回执未确认，请先核验这一条。");
                }
                EnterStep(OrderStep.ReadBack);
                var message = await ReconcileReceiptAsync(order, currentReceipt, token);
                var expected = creating ? ConsultationProgressState.ReadyToHandle : ConsultationProgressState.Handled;
                if (item.Progress?.State != expected)
                {
                    throw new InvalidOperationException(message);
                }
                item.IsChecked = false;
                completed++;
                BatchProgressBar.Value = completed;
                BatchProgressText.Text = $"{operation} · 已核验 {completed}/{count} 条";
                OrderProgressBar.Value = OrderStepCount;
                OrderProgressText.Text = $"Excel 第 {currentRow} 行 · {OrderStepCount}/{OrderStepCount} 步已完成";
            }
            outcome = "完成";
            return $"{operation}完成，已核验 {completed}/{count} 条。";
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            outcome = "用户停止";
            BatchProgressText.Text = $"{operation}已停止 · 已核验 {completed}/{count} 条";
            return $"批量{operation}已停止，已核验 {completed}/{count} 条。";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            progressTimer.Stop();
            outcome = error is TimeoutException ? "超时" : "待核对";
            BatchProgressText.Text = $"{operation}已停止 · 已核验 {completed}/{count} 条";
            var detail = error is TimeoutException && activeStep == OrderStep.Receipt
                ? "提交接口（POST submitWorkOrderAndInvite）45 秒内未收到回执。请核验该行结果后再继续。"
                : DescribeOrderError(error);
            if (!creating && activeStep == OrderStep.ReadBack)
            {
                detail = $"平台已返回该行办理成功，正在等待详情核验。请用「核验所选工单」重新查询。\n{detail}";
            }
            return LogOrderIssue("批量工单中断", new { batchId = batch.Id, importId = import.Id, stage = role.Stage.ToString(),
                    excelRow = currentRow, orderNumber, completed, rows = count, phase, elapsedMs = (long)Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds,
                    detail, errorType = error.GetType().Name,
                    httpStatus = currentReceipt?.HttpStatus ?? (error as PendingAccessDeniedException)?.HttpStatus,
                    platformCode = currentReceipt?.PlatformCode ?? (error as PendingAccessDeniedException)?.PlatformCode },
                $"{operation}已停止 · Excel 第 {currentRow} 行 · 已核验 {completed}/{count} 条\n{phase}：{detail}");
        }
        finally
        {
            progressTimer.Stop();
            _batch = null;
            ClearPreparation();
            SenderWebView.IsEnabled = HandlerWebView.IsEnabled = true;
            StopBatchButton.Visibility = Visibility.Collapsed;
            if (!_closed) RefreshRows();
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
