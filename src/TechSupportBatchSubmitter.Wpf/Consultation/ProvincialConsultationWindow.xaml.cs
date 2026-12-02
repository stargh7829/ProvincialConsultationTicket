using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TechSupportBatchSubmitter.Core.Consultation;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

public partial class ProvincialConsultationWindow : Window
{
    private const string DefaultRecipientName = "蔡依宁";
    private const double MinimumLoginWidth = 380;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResponseWindow = TimeSpan.FromSeconds(45);
    private static readonly string DataDirectory =
        Path.Combine(Services.ApplicationPaths.RootDirectory, "ProvincialConsultation");
    private readonly ConsultationWorkbookReader _reader = new();
    private readonly ConsultationProgressStore _progress = new(Path.Combine(DataDirectory, "Progress"));
    private readonly ConsultationImportStore _imports = new(Path.Combine(DataDirectory, "Imports"));
    private readonly ConsultationAuditLog _audit = new();
    private readonly BoundAccounts _accounts = new();
    private readonly string _recipientFile = Path.Combine(DataDirectory, "TransferRecipient.json");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RoleSession _sender;
    private readonly RoleSession _handler;
    private readonly HashSet<RoleSession> _pendingLoginChecks = [];
    private RoleSession? _presentedRole;
    private readonly Queue<(PreparedOrder Order, ConsultationSubmissionReceipt Receipt)> _receipts = new();

    private IReadOnlyList<ConsultationWorkItem> _items = [];
    private ConsultationImportBatch? _importBatch;
    private bool _refreshingImports;
    private string? _workbookPath;
    private PreparedOrder? _prepared;
    private PreparedOrder? _inFlight;
    private ProvincialIdentity? _recipient;
    private BatchRun? _batch;
    private long _inFlightSince;
    private bool _refreshingRows;
    private bool _refreshingAccounts;
    private bool _busy;
    private bool _closed;
    private bool _restored;
    private bool _loginExpanded;
    private GridLength _normalLoginWidth = new(435);

    public ProvincialConsultationWindow()
    {
        InitializeComponent();
        LoginColumn.MinWidth = MinimumLoginWidth;
        VersionBadge.Text = $"v{GetType().Assembly.GetName().Version?.ToString(3)}";
        _sender = CreateRole(AccountChoice.Sender, "Sender", ConsultationStage.Create, SenderWebView);
        _handler = CreateRole(AccountChoice.Handler, "Handler", ConsultationStage.Handle, HandlerWebView);
        UpdateRecipient(null);
        AccountList.ItemsSource = new[] { AccountChoice.Sender, AccountChoice.Handler };
        SynchronizeAccountPicker();
        PresentBrowser();
    }

    private RoleSession CurrentRole => WorkflowTabs.SelectedIndex == 1 ? _handler : _sender;

    private RoleSession CreateRole(AccountChoice account, string directory, ConsultationStage stage, WebView2 view)
    {
        var browser = new ProvincialConsultationBrowser(view, _audit,
            Path.Combine(DataDirectory, "Profiles", directory), stage);
        var role = new RoleSession(account, stage, browser);
        browser.BeforeSubmission = attempt => ClaimSubmission(role, attempt);
        browser.SubmissionStatusChanged += (message, _) => StatusText.Text = message;
        browser.LoginPageChanged += () => _ = Dispatcher.InvokeAsync(() => OnLoginPageChangedAsync(role));
        browser.ReceiptReceived += (attempt, receipt) =>
        {
            if (_inFlight is { } order && order.Attempt.AttemptId == attempt.AttemptId)
            {
                _inFlight = null;
                if (_batch is { } batch && order.BatchId == batch.Id)
                {
                    batch.Receipt?.TrySetResult(receipt);
                }
                else
                {
                    _receipts.Enqueue((order, receipt));
                    ProcessNextReceipt();
                }
            }
        };
        return role;
    }

    private async Task OnLoginPageChangedAsync(RoleSession role)
    {
        if (_closed) return;
        if (role.Browser.IsLoginPage)
        {
            _pendingLoginChecks.Remove(role);
            SetIdentity(role, null, role.Status == "待绑定" ? "待绑定" : "待登录");
            return;
        }

        if (_busy)
        {
            if (role.Identity is null) _pendingLoginChecks.Add(role);
            return;
        }
        await RunAsync(token => ActivateRoleAsync(role, token));
    }

    private async void OpenLogin_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(token => ActivateRoleAsync(CurrentRole, token, refillLoginForm: true));

    private async void CheckLogin_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(token => ActivateRoleAsync(CurrentRole, token, refillLoginForm: true));

    private async Task<string> ActivateRoleAsync(RoleSession role, CancellationToken token, bool refillLoginForm = false)
    {
        if (_accounts.Read(role.Slot) is null)
        {
            return await OpenLoginAsync(role, token);
        }

        role.Open = true;
        PresentBrowser();
        if (role.Browser.IsLoginPage && role.LoginFormFilled && !refillLoginForm)
        {
            return await OpenLoginAsync(role, token);
        }
        if (!role.Browser.IsPlatformOpen || role.Browser.IsLoginPage)
        {
            await ShowBrowserAsync(role, ProvincialConsultationRoutes.Dashboard, token);
        }

        if (!role.Browser.IsLoginPage)
        {
            try
            {
                var identity = await CheckIdentityAsync(role, token);
                return $"{role.Label}已登录（{identity.Name}）。";
            }
            catch (RoleAccountMismatchException error)
            {
                return $"{error.Message} {await OpenLoginAsync(role, token, refill: true)}";
            }
            catch (RoleLoginRequiredException)
            {
                return await OpenLoginAsync(role, token, refill: true);
            }
        }

        return await OpenLoginAsync(role, token, refillLoginForm);
    }

    private async Task<ProvincialIdentity> CheckIdentityAsync(RoleSession role, CancellationToken token)
    {
        _pendingLoginChecks.Remove(role);
        try
        {
            var credential = _accounts.Read(role.Slot);
            if (credential is null || !role.Browser.IsPlatformOpen || role.Browser.IsLoginPage)
            {
                SetIdentity(role, null, credential is null ? "待绑定" : "待登录");
                throw new RoleLoginRequiredException(role);
            }

            var identity = await role.Browser.ReadIdentityAsync(token);
            if (identity is null)
            {
                SetIdentity(role, null);
                _audit.Write("角色会话失效", new { stage = role.Stage.ToString(), boundSlot = role.Slot });
                throw new RoleLoginRequiredException(role);
            }
            var other = role == _sender ? _handler : _sender;
            var bindingMatches = MatchesLogin(credential.Login, identity.Login);
            var usedByOtherRole = other.Identity?.Id == identity.Id;
            if (!bindingMatches || usedByOtherRole)
            {
                SetIdentity(role, null, "账号不匹配");
                _audit.Write("角色账号核验不符", new { stage = role.Stage.ToString(), boundSlot = role.Slot,
                    bindingMatches, usedByOtherRole });
                throw new RoleAccountMismatchException($"请使用为「{role.Label}」单独绑定的账号登录。");
            }

            if (role.Identity?.Id != identity.Id)
            {
                _audit.Write("核验角色账号", new { stage = role.Stage.ToString(), boundSlot = role.Slot });
            }
            role.LoginFormFilled = false;
            SetIdentity(role, identity);
            return identity;
        }
        catch (InvalidOperationException error) when (error is not RoleLoginRequiredException and not RoleAccountMismatchException)
        {
            SetIdentity(role, null, "待核验");
            _audit.Write("角色登录核验失败", new { stage = role.Stage.ToString(), boundSlot = role.Slot });
            throw new InvalidOperationException($"{role.Label}：{error.Message}", error);
        }
        finally
        {
            _pendingLoginChecks.Remove(role);
        }
    }

    private void SetIdentity(RoleSession role, ProvincialIdentity? identity, string status = "待登录")
    {
        var changed = role.Identity?.Id != identity?.Id;
        if (changed) ClearPreparation();
        role.Identity = identity;
        role.Status = identity is null ? status : $"{identity.Name}（已登录）";
        AccountStatus.Text = $"{_sender.Label}：{_sender.Status}    {_handler.Label}：{_handler.Status}";
        if (changed && role == _handler && CurrentRole == _handler) RefreshRows();
    }

    private static bool MatchesLogin(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private async void InitializeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_restored) return;
        _restored = true;
        await RunAsync(async token =>
        {
            RestoreBindingStatus(_sender);
            RestoreBindingStatus(_handler);
            if (File.Exists(_recipientFile))
            {
                try
                {
                    UpdateRecipient(JsonSerializer.Deserialize<ProvincialIdentity>(File.ReadAllBytes(_recipientFile)));
                }
                catch (JsonException)
                {
                    _audit.Write("恢复转办人失败", new { reason = "本机记录格式异常" });
                }
            }
            var batches = _imports.List();
            if (batches.FirstOrDefault() is { } latest)
            {
                BindImports(batches, latest);
                return await LoadImportAsync(latest, null, token);
            }
            var previous = _progress.LastWorkbook();
            return previous is not null && File.Exists(previous)
                ? await ImportAsync(previous, token)
                : "登录发起账号后可提交并转办。";
        });
        await RunAsync(token => OpenLoginAsync(_sender, token));
    }

    private void RestoreBindingStatus(RoleSession role)
    {
        try
        {
            SetIdentity(role, null, _accounts.Read(role.Slot) is null ? "待绑定" : "待核验");
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or
            IOException or UnauthorizedAccessException or JsonException)
        {
            SetIdentity(role, null, "请重新绑定");
            LogOrderIssue("读取角色绑定失败", new { stage = role.Stage.ToString(), boundSlot = role.Slot,
                errorType = error.GetType().Name }, "");
        }
    }

    private async void ChooseRecipient_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_sender, batch: false, async token =>
        {
            ClearPreparation();
            var identity = await CheckIdentityAsync(_sender, token);
            return SelectRecipient(identity, token) is { } person
                ? $"转办人已选为 {person.DisplayName}。" : "已取消更改转办人。";
        }, actionName: "更改转办人");

    private async Task<ProvincialIdentity?> GetRecipientAsync(ProvincialIdentity sender, CancellationToken token)
    {
        if (_recipient is { } selected && selected.Id != sender.Id) return selected;
        if (_recipient is not null || sender.Name == DefaultRecipientName)
        {
            return SelectRecipient(sender, token, message: "请核对转办人，转办人须与发起账号不同。");
        }

        var matches = await QueryRecipientsAsync(DefaultRecipientName, sender, token);
        if (UseUniqueDefaultRecipient(matches) is { } recipient) return recipient;

        _audit.Write("默认转办人需确认", new { importId = _importBatch?.Id, complete = matches.Complete,
            exactMatches = matches.People.Count(person => person.Name == DefaultRecipientName) });
        return SelectRecipient(sender, token, matches, "平台目录无法唯一确认默认转办人，请核对姓名和登录名。");
    }

    private ProvincialIdentity? UseUniqueDefaultRecipient(MatchingRecipients matches)
    {
        var exact = matches.People.Where(person => person.Name == DefaultRecipientName).Take(2).ToArray();
        if (!matches.Complete || exact.Length != 1) return null;
        UpdateRecipient(exact[0]);
        _audit.Write("已核验默认转办人", new { importId = _importBatch?.Id });
        return exact[0];
    }

    private async Task<MatchingRecipients> QueryRecipientsAsync(string name, ProvincialIdentity sender,
        CancellationToken token)
    {
        try
        {
            var result = await _sender.Browser.FindRecipientsAsync(name, sender.Id, token);
            _audit.Write("查询转办人员目录", new { matchCount = result.People.Length, result.Complete });
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LogOrderIssue("查询转办人员目录失败", new { detail = DescribeOrderError(error), errorType = error.GetType().Name }, "");
            throw;
        }
    }

    private ProvincialIdentity? SelectRecipient(ProvincialIdentity sender, CancellationToken token,
        MatchingRecipients? matches = null, string? message = null)
    {
        var dialog = new TransferRecipientDialog(name => QueryRecipientsAsync(name, sender, token),
            _recipient?.Name ?? DefaultRecipientName, matches, message) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Recipient is { } recipient)
        {
            SaveRecipient(recipient);
            return recipient;
        }
        return null;
    }

    private void SaveRecipient(ProvincialIdentity recipient)
    {
        var temporary = _recipientFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_recipientFile)!);
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(recipient));
            File.Move(temporary, _recipientFile, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        UpdateRecipient(recipient);
        _audit.Write("选定转办人", new { importId = _importBatch?.Id });
    }

    private void UpdateRecipient(ProvincialIdentity? recipient)
    {
        _recipient = recipient;
        RecipientText.Text = recipient is null ? $"默认转办人：{DefaultRecipientName}" : $"转办人：{recipient.DisplayName}";
    }

    private async void OpenWorkbook_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择省平台咨询工单 Excel",
            Filter = "Excel 工作簿 (*.xlsx)|*.xlsx"
        };
        if (dialog.ShowDialog(this) == true)
        {
            await RunAsync(token => ImportAsync(dialog.FileName, token));
        }
    }

    private async Task<string> ImportAsync(string path, CancellationToken token)
    {
        ClearPreparation();
        var (batch, workbook) = await Task.Run(() => _imports.Add(path, _reader, token), token);
        BindImports(_imports.List(), batch);
        return await LoadImportAsync(batch, workbook, token);
    }

    private async void ImportBatch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingImports || _sender is null || ImportBatchList.SelectedItem is not ConsultationImportBatch batch ||
            batch.Id == _importBatch?.Id) return;
        await RunAsync(async token =>
        {
            try
            {
                return await LoadImportAsync(batch, null, token);
            }
            finally
            {
                if (_importBatch?.Id != batch.Id)
                {
                    BindImports(_imports.List(), _importBatch);
                }
            }
        });
    }

    private void BindImports(IReadOnlyList<ConsultationImportBatch> batches, ConsultationImportBatch? selected)
    {
        _refreshingImports = true;
        try
        {
            ImportBatchList.ItemsSource = batches;
            ImportBatchList.SelectedValue = selected?.Id;
        }
        finally
        {
            _refreshingImports = false;
        }
    }

    private async Task<string> LoadImportAsync(ConsultationImportBatch batch, ConsultationWorkbook? imported,
        CancellationToken token)
    {
        ClearPreparation();
        var workbook = imported ?? await Task.Run(() => _reader.Read(_imports.SnapshotPath(batch), token), token);
        var path = batch.SourcePath;
        var journal = _progress.Read(path);
        var batches = (IReadOnlyList<ConsultationImportBatch>)ImportBatchList.ItemsSource;
        var ownsLegacy = batches.Last(item => string.Equals(item.SourcePath, path, StringComparison.OrdinalIgnoreCase)).Id
            == batch.Id;
        var keyedRows = workbook.Rows.Select(row => (Row: row,
            Key: row.Draft is { } draft ? ManualConsultationSubmission.DraftKeyFor(draft) : null)).ToArray();
        var duplicates = keyedRows.Where(pair => pair.Key is not null).GroupBy(pair => pair.Key)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var items = keyedRows.Select(pair => new ConsultationWorkItem(pair.Row, pair.Key,
            duplicates.Contains(pair.Key), pair.Key is { } key ? journal.GetValueOrDefault(key) : null,
            batch.Id, ownsLegacy)).ToArray();
        var valid = items.Count(item => item.CanAct);
        var recovered = items.Count(item => item.Progress is not null);
        var standardized = items.Count(item => item.Row.Draft?.Item is { } option && option.Label != item.Input.Item);
        _audit.Write(imported is null ? "打开导入批次" : "导入咨询工单",
            new { importId = batch.Id, inputRows = items.Length, validRows = valid, standardized, recovered });
        _importBatch = batch;
        _workbookPath = path;
        _items = items;
        TotalCount.Text = items.Length.ToString();
        ValidCount.Text = valid.ToString();
        InvalidCount.Text = (items.Length - valid).ToString();
        WorkbookInfo.Text = $"{workbook.SheetName}  ·  {items.Length} 条工单";
        RefreshRows();
        return items.Length == 0 ? "当前工作簿没有工单数据。"
            : recovered == 0 ? $"已读取 {items.Length} 条工单。登录发起账号后可提交并转办。"
            : $"已读取 {items.Length} 条工单，并恢复 {recovered} 条历史进度。";
    }

    private async void Create_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_sender, batch: false, async token =>
        {
            ClearPreparation();
            RequireNoInFlightOrder();
            var identity = await CheckIdentityAsync(_sender, token);
            var item = SelectedItem();
            if (item.Progress is not null)
            {
                throw new InvalidOperationException("这条工单已有发起记录。请查看当前状态或核验工单。");
            }

            var recipient = await GetRecipientAsync(identity, token);
            if (recipient is null) return "请选择转办人后再提交。";
            var form = await PrepareFormAsync(_sender, item, identity.Id, recipient, null, token);
            PrepareOrder(_sender, item, identity.Id, recipient, form, null);
            return $"第 {item.RowNumber} 行将转办给 {recipient.Name}。请在左侧省平台弹窗确认。";
        });

    private async void Handle_Click(object sender, RoutedEventArgs e) =>
        await RunOrderActionAsync(_handler, batch: false, async token =>
        {
            ClearPreparation();
            RequireNoInFlightOrder();
            var handler = await CheckIdentityAsync(_handler, token);
            var item = SelectedItem();
            var senderId = item.Progress?.SenderId ?? "";
            var form = await PrepareFormAsync(_handler, item, senderId, handler, null, token);
            PrepareOrder(_handler, item, senderId, handler, form, null);
            return $"已为工单 {item.Number} 填入同意和原行备注。请在左侧省平台弹窗确认。";
        });

    private async Task<(string Key, string[] Baseline, string? HandlingId)> PrepareFormAsync(RoleSession role, ConsultationWorkItem item,
        string senderId, ProvincialIdentity handler, string? batchId, CancellationToken token)
    {
        var draft = item.Row.Draft!;
        var batch = batchId is not null;
        if (role == _sender)
        {
            var baseline = await role.Browser.FindCreatedAsync(draft, senderId, token);
            await ShowBrowserAsync(role, ProvincialConsultationRoutes.Add, token);
            var preview = await role.Browser.PrepareTransferAsync(draft, senderId, handler, token);
            if (!preview.HasSingleRecipient || !preview.CanTransferDirectly || !preview.HasInitiator || !preview.HasCity)
            {
                throw new InvalidOperationException("请核对网页显示的发起身份、所属层级和转办权限。");
            }

            _audit.Write("预填发起表单", new { batchId, excelRow = item.RowNumber, knownMatches = baseline.Numbers.Length });
            var confirmation = await role.Browser.OpenCreateConfirmationAsync(draft, senderId, handler, token, batch);
            return (confirmation.Key, baseline.Numbers, null);
        }

        if (item.Progress is not { State: ConsultationProgressState.ReadyToHandle, Number: { } number } progress)
        {
            throw new InvalidOperationException("请选中一条已转办且待办理的工单。");
        }
        if (progress.SenderId != senderId || progress.HandlerId != handler.Id)
        {
            throw new InvalidOperationException("登录身份与这条工单的发起、处理账号对不上。");
        }

        var pending = await role.Browser.FindAssignedAsync(number, draft, senderId, handler.Id, token);
        _audit.Write("核验处理账号待办", new { batchId, excelRow = item.RowNumber, orderNumber = number });
        await ShowBrowserAsync(role, ProvincialConsultationRoutes.Pending(pending.HandlingId), token);
        await role.Browser.FillAssignedAsync(pending, draft, senderId, handler.Id, token);
        _audit.Write("预填办理表单", new { batchId, excelRow = item.RowNumber, orderNumber = number });
        var prepared = await role.Browser.OpenHandleConfirmationAsync(pending, draft, token, batch);
        return (prepared.Key, progress.PreviouslyKnownNumbers, pending.HandlingId);
    }

    private PreparedOrder PrepareOrder(RoleSession role, ConsultationWorkItem item,
        string senderId, ProvincialIdentity handler, (string Key, string[] Baseline, string? HandlingId) form,
        string? batchId)
    {
        var attempt = role.Browser.Authorize(role.Stage, item.Row, item.Number, form.Key, form.HandlingId);
        return _prepared = new(_workbookPath!, item, attempt, senderId, handler.Id,
            item.Progress, form.Baseline, batchId, _importBatch!.Id);
    }

    private void RequireNoInFlightOrder()
    {
        if (_inFlight is not null)
        {
            throw new InvalidOperationException("上一条工单正在等待平台回执，请先核验结果。");
        }
    }

    private bool ClaimSubmission(RoleSession role, ManualConsultationSubmission attempt)
    {
        if (_closed || CurrentRole != role || _prepared is not { } order ||
            order.Attempt.AttemptId != attempt.AttemptId || _inFlight is not null ||
            _workbookPath != order.Path || _importBatch?.Id != order.ImportId || OrdersGrid.SelectedItem != order.Item ||
            (role == _sender
                ? _sender.Identity?.Id != order.SenderId || _recipient?.Id != order.HandlerId
                : _handler.Identity?.Id != order.HandlerId))
        {
            return false;
        }
        if (order.BatchId is { } batchId
            ? _batch?.Id != batchId || _batch.Stop.IsCancellationRequested
            : _busy)
        {
            return false;
        }

        var state = attempt.Stage == ConsultationStage.Create
            ? ConsultationProgressState.CreateUnverified : ConsultationProgressState.HandleUnverified;
        var pending = new ConsultationProgress(state, attempt.OrderNumber, order.SenderId, order.HandlerId,
            attempt.AttemptId, order.Baseline, order.ImportId);
        if (!_progress.TryChange(order.Path, attempt.DraftKey, order.Previous, pending))
        {
            return false;
        }

        _prepared = null;
        _inFlight = order;
        _inFlightSince = Stopwatch.GetTimestamp();
        order.Item.SetProgress(pending);
        UpdateRecoveryField();
        return true;
    }

    private async void Verify_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(async token =>
        {
            ClearPreparation();
            var item = SelectedItem();
            if (item.Progress is not { } progress)
            {
                throw new InvalidOperationException("当前工单待发起，发起后可以核验编号及进度。");
            }

            if (_inFlight?.Attempt.AttemptId == progress.AttemptId &&
                Stopwatch.GetElapsedTime(_inFlightSince) < ResponseWindow)
            {
                throw new InvalidOperationException("当前工单正在等待平台回执，请稍后核验。");
            }

            var fallback = RecoveryNumber.Text.Trim();
            if (fallback.Length > 0 && !ProvincialConsultationRoutes.IsOrderNumber(fallback))
            {
                throw new InvalidOperationException("请填入 13 位平台工单编号，或留空自动查找。");
            }
            return await ReconcileAsync(_workbookPath!, item, progress, fallback.Length == 0 ? null : fallback, token);
        });

    private void ProcessNextReceipt()
    {
        if (_closed || _busy || !_receipts.TryDequeue(out var entry)) return;
        _ = RunAsync(async token =>
        {
            return await ReconcileReceiptAsync(entry.Order, entry.Receipt, token);
        });
    }

    private Task<string> ReconcileReceiptAsync(PreparedOrder order, ConsultationSubmissionReceipt receipt, CancellationToken token)
    {
        if (order.Item.Progress is not { } pending || pending.AttemptId != order.Attempt.AttemptId)
        {
            return Task.FromResult("已收到平台回执，请选中对应工单核对当前进度。");
        }
        var candidate = receipt.OrderNumber is { } number &&
            !pending.PreviouslyKnownNumbers.Contains(number) ? number : null;
        return ReconcileAsync(order.Path, order.Item, pending, candidate, token);
    }

    private async Task<string> ReconcileAsync(string path, ConsultationWorkItem item, ConsultationProgress progress,
        string? candidate, CancellationToken token)
    {
        var draft = item.Row.Draft!;
        if (progress.State == ConsultationProgressState.CreateUnverified)
        {
            var senderIdentity = await CheckIdentityAsync(_sender, token);
            if (senderIdentity.Id != progress.SenderId)
            {
                throw new InvalidOperationException("请使用本条工单原来的发起账号核验结果。");
            }

            var observed = await _sender.Browser.FindCreatedAsync(draft, progress.SenderId, token, progress.HandlerId);
            var newNumbers = observed.Numbers.Except(progress.PreviouslyKnownNumbers).ToArray();
            var number = candidate ?? progress.Number ?? (newNumbers.Length == 1 ? newNumbers[0] : null);
            if (number is null || !newNumbers.Contains(number))
            {
                _audit.Write("发起结果待核验", new { excelRow = item.RowNumber, progress.AttemptId, candidateCount = newNumbers.Length });
                return newNumbers.Length > 1
                    ? "查询到多条匹配工单，请从平台回执核对实际编号，再补录编号核验。"
                    : "平台暂未查到对应的新工单。请稍后点「核验所选工单」。";
            }

            if (progress.Number != number)
            {
                var numbered = progress with { Number = number };
                SaveProgress(path, item, progress, numbered);
                progress = numbered;
            }
            if (!observed.AssignedNumbers.Contains(number))
            {
                throw new InvalidOperationException("已找到工单编号，平台列表尚未核验到指定转办人和待办理状态。");
            }
            SaveProgress(path, item, progress, progress with { State = ConsultationProgressState.ReadyToHandle });
            _audit.Write("转办结果已核验", new { excelRow = item.RowNumber, progress.AttemptId, orderNumber = number });
            return $"工单 {number} 已转办，平台发起列表已核验转办人。可进入「处理账号」办理。";
        }

        if (progress.Number is not { } existing)
        {
            throw new InvalidOperationException("本地进度缺少工单编号，请查看日志核对。");
        }
        var identity = await CheckIdentityAsync(_handler, token);
        if (identity.Id != progress.HandlerId)
        {
            throw new InvalidOperationException("请用这条工单原来的处理账号核验。");
        }

        if (progress.State == ConsultationProgressState.ReadyToHandle)
        {
            await _handler.Browser.FindAssignedAsync(existing, draft, progress.SenderId, progress.HandlerId, token);
            _audit.Write("回读待办身份和内容", new { excelRow = item.RowNumber, orderNumber = existing });
            return $"工单 {existing} 仍在处理账号待办中。";
        }

        await _handler.Browser.OpenDetailAsync(existing, token);
        var detail = await _handler.Browser.VerifyDetailAsync(existing, token);
        _audit.Write("回读办理结果", new { excelRow = item.RowNumber, orderNumber = existing,
            progress.ImportId, progress.AttemptId, detail.MatchesOrder, detail.Agreed });
        if (!detail.MatchesOrder)
        {
            return $"平台详情中的工单编号暂未核对到 {existing}。请点「核验所选工单」重新读取。";
        }
        if (!detail.Agreed)
        {
            return $"工单 {existing} 的最新「工单处理」记录暂未查到「同意」。请点「核验所选工单」重新读取。";
        }
        if (progress.State == ConsultationProgressState.HandleUnverified)
        {
            SaveProgress(path, item, progress, progress with { State = ConsultationProgressState.Handled });
        }
        return $"工单 {existing} 已办理，平台流转记录已核实「同意」。";
    }

    private void SaveProgress(string path, ConsultationWorkItem item, ConsultationProgress previous, ConsultationProgress updated)
    {
        if (!_progress.TryChange(path, item.Key!, previous, updated))
        {
            throw new InvalidOperationException("工单进度已由另一窗口更新，请重新读取清单。");
        }

        item.SetProgress(updated);
        if (path == _workbookPath && _items.FirstOrDefault(row => row.Key == item.Key) is { } current)
        {
            if (current != item) current.SetProgress(updated);
            RefreshRows();
        }
    }

    private async void Workflow_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_sender is null || !ReferenceEquals(e.Source, WorkflowTabs) || CurrentRole == _presentedRole) return;
        ClearPreparation();
        SynchronizeAccountPicker();
        PresentBrowser();
        RefreshRows();
        var role = CurrentRole;
        if (!_busy)
        {
            await RunAsync(token =>
            {
                _audit.Write("切换账号角色", new { stage = role.Stage.ToString(), boundSlot = role.Slot });
                return ActivateRoleAsync(role, token);
            });
        }
    }

    private void RefreshRows()
    {
        var selected = OrdersGrid.SelectedItem as ConsultationWorkItem;
        var isHandling = CurrentRole == _handler;
        var handlerId = _handler.Identity?.Id;
        var visible = isHandling
            ? _items.Where(item => handlerId is not null && !item.IsOtherBatch && item.Progress is { } progress &&
                progress.HandlerId == handlerId && progress.State != ConsultationProgressState.CreateUnverified).ToArray()
            : _items;
        _refreshingRows = true;
        try
        {
            OrdersGrid.ItemsSource = visible;
            OrdersGrid.SelectedItem = visible.Contains(selected) ? selected
                : visible.FirstOrDefault(item => item.CanAct && (isHandling
                    ? item.Progress?.State == ConsultationProgressState.ReadyToHandle
                    : item.Progress is null)) ?? visible.FirstOrDefault();
            if (OrdersGrid.SelectedItem is { } current) OrdersGrid.ScrollIntoView(current);
        }
        finally
        {
            _refreshingRows = false;
        }
        WorkbookEmptyState.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = _workbookPath is null ? "读取清单后显示工单"
            : !isHandling ? "当前清单没有工单"
            : handlerId is null ? "登录处理账号后查看本清单工单" : "本清单暂无转给此账号的工单";
        UpdateRecoveryField();
    }

    private void OrderSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingRows || _sender is null) return;
        ClearPreparation();
        UpdateRecoveryField();
    }

    private void UpdateRecoveryField()
    {
        RecoveryNumber.Visibility = (OrdersGrid.SelectedItem as ConsultationWorkItem)?.Progress
            is { State: ConsultationProgressState.CreateUnverified, Number: null }
            ? Visibility.Visible : Visibility.Collapsed;
        RecoveryNumber.Text = "";
    }

    private ConsultationWorkItem SelectedItem()
    {
        if (OrdersGrid.SelectedItem is not ConsultationWorkItem { CanAct: true } item || _workbookPath is null)
        {
            throw new InvalidOperationException("请从本清单选中一条校验通过的工单。");
        }
        if (item.IsOtherBatch)
        {
            throw new InvalidOperationException("这条工单已有其他批次的进度，请切回原导入批次。");
        }
        return item;
    }

    private void ClearPreparation()
    {
        _prepared = null;
        _sender?.Browser.ClearAuthorization();
        _handler?.Browser.ClearAuthorization();
    }

    private void PresentBrowser()
    {
        var role = CurrentRole;
        _presentedRole = role;
        BrowserRoleTitle.Text = $"{role.Label}网页";
        SenderWebView.Visibility = role == _sender && role.Open ? Visibility.Visible : Visibility.Collapsed;
        HandlerWebView.Visibility = role == _handler && role.Open ? Visibility.Visible : Visibility.Collapsed;
        LoginEmptyState.Visibility = role.Open ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ShowBrowserAsync(RoleSession role, string route, CancellationToken token)
    {
        RestoreLoginPane();
        role.Open = true;
        PresentBrowser();
        await role.Browser.NavigateAsync(route, token);
    }

    private async Task<string> OpenLoginAsync(RoleSession role, CancellationToken token, bool refill = false)
    {
        ClearPreparation();
        var credential = _accounts.Read(role.Slot);
        role.Open = true;
        PresentBrowser();
        SetIdentity(role, null, credential is null ? "待绑定" : "待登录");
        if (!role.Browser.IsLoginPage)
        {
            role.LoginFormFilled = false;
            await ShowBrowserAsync(role, ProvincialConsultationRoutes.Login, token);
        }
        if (credential is null)
        {
            role.LoginFormFilled = false;
            return $"请点「账号绑定」，设置{role.Label}的登录名和密码。";
        }
        if (!role.LoginFormFilled || refill)
        {
            await role.Browser.FillLoginAsync(credential, token);
            role.LoginFormFilled = true;
            _audit.Write("打开角色登录页", new { stage = role.Stage.ToString(), boundSlot = role.Slot });
        }

        return $"请在左侧填写{role.Label}的验证码，再点击登录。";
    }

    private void SynchronizeAccountPicker()
    {
        _refreshingAccounts = true;
        try
        {
            AccountList.SelectedItem = CurrentRole.Account;
        }
        finally
        {
            _refreshingAccounts = false;
        }
    }

    private async void BindAccount_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(token => BindRoleAsync(CurrentRole, token));

    private async Task<string> BindRoleAsync(RoleSession role, CancellationToken token)
    {
        ClearPreparation();
        var dialog = new AccountBindingDialog(_accounts, role.Account) { Owner = this };
        if (dialog.ShowDialog() != true) return "已取消账号绑定。";

        role.LoginFormFilled = false;
        SetIdentity(role, null, "待核验");
        _audit.Write("更新角色账号绑定", new { stage = role.Stage.ToString(), boundSlot = role.Slot });
        return await ActivateRoleAsync(role, token, refillLoginForm: true);
    }

    private void Account_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingAccounts || _busy || _sender is null || AccountList.SelectedItem is not AccountChoice choice) return;
        WorkflowTabs.SelectedIndex = choice == AccountChoice.Handler ? 1 : 0;
    }

    private void ShowGuide_Click(object sender, RoutedEventArgs e)
    {
        if (_batch is null) ClearPreparation();
        var dialog = new CuteDialog("工单操作步骤",
            $"1. 在「发起账号」登录。转办人默认为{DefaultRecipientName}，需要调整时点「更改转办人」。\n"
            + "2. 导入 Excel。上方默认选中新批次，两个标签共用当前批次。\n"
            + "3. 在「发起账号」点「全部提交并转办」。确认后，每隔至少 10 秒处理一条。也可选一条再点「提交并转办」。\n"
            + "4. 切到「处理账号」登录，点「全部审核」。工具会按清单逐条核对工单并带入原行备注。也可办理单条。\n"
            + "5. 若显示待核验，点「核验所选工单」。日志记录每次请求与核验结果。",
            showCancel: false) { Owner = this };
        dialog.ShowDialog();
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_audit.DirectoryPath);
            Process.Start(new ProcessStartInfo(_audit.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            StatusText.Text = error.Message;
        }
    }

    private Task RunOrderActionAsync(RoleSession role, bool batch, Func<CancellationToken, Task<string>> action,
        string? actionName = null) =>
        RunAsync(async token =>
        {
            var item = OrdersGrid.SelectedItem as ConsultationWorkItem;
            var context = new
            {
                stage = role.Stage.ToString(),
                mode = batch ? "batch" : "single",
                actionName,
                importId = _importBatch?.Id,
                excelRow = batch ? null : item?.RowNumber
            };
            try
            {
                _audit.Write("点击工单操作", context);
                if (!role.Browser.IsPlatformOpen && _accounts.Read(role.Slot) is not null)
                {
                    await ShowBrowserAsync(role, ProvincialConsultationRoutes.Dashboard, token);
                }
                return await action(token);
            }
            catch (RoleLoginRequiredException error)
            {
                var needsBinding = error.Role.Status == "待绑定";
                var message = $"{error.Message} 登录后重新操作。";
                message = LogOrderIssue("工单操作未开始", new { operation = context, reason = error.Role.Status,
                    requiredStage = error.Role.Stage.ToString(), detail = error.Message }, message);
                var dialog = new CuteDialog(needsBinding ? "请先绑定账号" : "请先登录", message,
                    showCancel: true, confirmText: needsBinding ? "去绑定" : "去登录") { Owner = this };
                if (dialog.ShowDialog() == true)
                {
                    WorkflowTabs.SelectedIndex = error.Role == _handler ? 1 : 0;
                    try
                    {
                        return needsBinding ? await BindRoleAsync(error.Role, token) : await OpenLoginAsync(error.Role, token);
                    }
                    catch (Exception navigationError) when (navigationError is not OperationCanceledException)
                    {
                        var detail = DescribeOrderError(navigationError);
                        return ShowOrderIssue("请核对登录", detail, "角色登录页未打开", new
                        {
                            operation = context, requiredStage = error.Role.Stage.ToString(), detail,
                            errorType = navigationError.GetType().Name, errorCode = navigationError.HResult
                        });
                    }
                }
                return message;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                ClearPreparation();
                var detail = DescribeOrderError(error);
                return ShowOrderIssue("请核对工单操作", detail, "工单操作中断", new
                {
                    operation = context, phase = "操作前检查", detail,
                    orderNumber = item?.Number,
                    httpStatus = (error as PendingAccessDeniedException)?.HttpStatus,
                    platformCode = (error as PendingAccessDeniedException)?.PlatformCode,
                    errorType = error.GetType().Name, errorCode = error.HResult
                });
            }
        });

    private static string DescribeOrderError(Exception error) => error switch
    {
        WebView2RuntimeNotFoundException => "未检测到 Microsoft Edge WebView2 Runtime。",
        UnauthorizedAccessException => "无法访问本机工单文件或日志目录。",
        IOException => "本机工单文件或日志读写失败，请核对文件是否由其他窗口占用。",
        InvalidOperationException => error.Message,
        _ => $"操作遇到程序错误（{error.GetType().Name}）。"
    };

    private string LogOrderIssue(string action, object data, string message)
    {
        try
        {
            _audit.Write(action, data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return message + "\n本机日志写入失败。";
        }
        return message;
    }

    private string ShowOrderIssue(string title, string message, string action, object data)
    {
        message = LogOrderIssue(action, data, message);
        if (!_closed)
        {
            StatusText.Text = message;
            new CuteDialog(title, message, showCancel: false) { Owner = this }.ShowDialog();
        }
        return message;
    }

    private async Task RunAsync(Func<CancellationToken, Task<string>> action)
    {
        if (_busy || _closed) return;
        _busy = true;
        BrowserActions.IsEnabled = WorkbookActions.IsEnabled = WorkflowTabs.IsEnabled = OrdersGrid.IsEnabled = false;
        StatusText.Text = "正在核对…";
        try
        {
            StatusText.Text = await action(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_closed)
        {
        }
        catch (WebView2RuntimeNotFoundException)
        {
            StatusText.Text = "未检测到 Microsoft Edge WebView2 Runtime，Excel 导入功能仍可使用。";
        }
        catch (Exception error)
        {
            ClearPreparation();
            StatusText.Text = error.Message;
        }
        finally
        {
            _busy = false;
            BrowserActions.IsEnabled = WorkbookActions.IsEnabled = WorkflowTabs.IsEnabled = OrdersGrid.IsEnabled = true;
            ProcessNextReceipt();
            if (!_closed && !_busy && _pendingLoginChecks.FirstOrDefault() is { } role)
            {
                _pendingLoginChecks.Remove(role);
                _ = OnLoginPageChangedAsync(role);
            }
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximized();
        }
        else if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e) => ToggleMaximized();
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximized() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void ToggleLoginPane_Click(object sender, RoutedEventArgs e) => SetLoginExpanded(!_loginExpanded);

    private void SetLoginExpanded(bool expanded)
    {
        if (_loginExpanded == expanded)
        {
            return;
        }
        if (expanded)
        {
            _normalLoginWidth = LoginColumn.Width;
        }

        _loginExpanded = expanded;
        LoginColumn.Width = expanded ? new GridLength(1, GridUnitType.Star) : _normalLoginWidth;
        SplitterColumn.Width = new GridLength(expanded ? 0 : 8);
        WorkspaceColumn.Width = expanded ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        WorkspacePane.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        LoginSplitter.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandLoginButton.Content = expanded ? "恢复分屏" : "放大页面";
    }

    private void ToggleLoginCollapse_Click(object sender, RoutedEventArgs e)
    {
        if (CollapsedLoginBar.Visibility == Visibility.Visible)
        {
            RestoreLoginPane();
            return;
        }

        SetLoginExpanded(false);
        _normalLoginWidth = LoginColumn.Width;
        LoginPane.Visibility = Visibility.Collapsed;
        CollapsedLoginBar.Visibility = Visibility.Visible;
        LoginSplitter.Visibility = Visibility.Collapsed;
        LoginColumn.MinWidth = 0;
        LoginColumn.Width = new GridLength(44);
        SplitterColumn.Width = new GridLength(8);
    }

    private void RestoreLoginPane()
    {
        if (CollapsedLoginBar.Visibility == Visibility.Visible)
        {
            CollapsedLoginBar.Visibility = Visibility.Collapsed;
            LoginColumn.MinWidth = MinimumLoginWidth;
            LoginColumn.Width = _normalLoginWidth;
            LoginSplitter.Visibility = Visibility.Visible;
            LoginPane.Visibility = Visibility.Visible;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _batch?.Stop.Cancel();
        ClearPreparation();
        _lifetime.Cancel();
        SenderWebView.Dispose();
        HandlerWebView.Dispose();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private sealed class RoleSession(AccountChoice account, ConsultationStage stage, ProvincialConsultationBrowser browser)
    {
        public AccountChoice Account { get; } = account;
        public string Label => Account.Label;
        public ConsultationStage Stage { get; } = stage;
        public ProvincialConsultationBrowser Browser { get; } = browser;
        public ProvincialIdentity? Identity { get; set; }
        public bool Open { get; set; }
        public int Slot => Account.Slot;
        public bool LoginFormFilled { get; set; }
        public string Status { get; set; } = "待核验";
    }

    private sealed class RoleAccountMismatchException(string message) : InvalidOperationException(message);

    private sealed class RoleLoginRequiredException(RoleSession role)
        : InvalidOperationException(role.Status == "待绑定"
            ? $"请先绑定「{role.Label}」，再登录省平台。"
            : $"「{role.Label}」还未登录省平台，或登录已过期。")
    {
        public RoleSession Role { get; } = role;
    }

    private sealed record PreparedOrder(string Path, ConsultationWorkItem Item, ManualConsultationSubmission Attempt,
        string SenderId, string HandlerId, ConsultationProgress? Previous, string[] Baseline, string? BatchId, string ImportId);
}
