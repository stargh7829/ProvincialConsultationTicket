using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TechSupportBatchSubmitter.Core.Consultation;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

internal sealed record NewFormPreview(
    string Recipient,
    bool HasSingleRecipient,
    bool CanTransferDirectly,
    bool HasInitiator,
    bool HasCity,
    bool MayRequireBusinessConfirmation);

internal sealed record PendingPreview(string Number, string HandlingId);
internal sealed record ProvincialIdentity(string Id, string Name, string Login)
{
    public string DisplayName => $"{Name} · {Login}";
}
internal sealed record MatchingRecipients(ProvincialIdentity[] People, bool Complete);
internal sealed record MatchingOrders(string[] Numbers, string[] AssignedNumbers);
internal sealed record NativeConfirmation(string Key);

internal sealed record DetailPreview(bool MatchesOrder, bool Agreed);

internal sealed class PendingAccessDeniedException(int? httpStatus = null, string? platformCode = null)
    : InvalidOperationException("平台拒绝打开办理表单，提示暂无权限。请用同一处理账号从省平台「应用类工作联系单 → 待办」打开这条工单。若仍提示暂无权限，请联系平台管理员核查办理权限。")
{
    public int? HttpStatus { get; } = httpStatus;
    public string? PlatformCode { get; } = platformCode;
}

internal sealed class ProvincialConsultationBrowser(
    WebView2 webView, ConsultationAuditLog audit, string? profileDirectory = null, ConsultationStage? fixedStage = null)
{
    private const string BridgeResource =
        "TechSupportBatchSubmitter.Wpf.Consultation.preview-bridge.js";
    private const string LocalBlockHeader = "X-Provincial-Local-Gate";
    private const string ConfirmationHeader = "X-Provincial-Confirmation";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<string> Bridge = new(() =>
    {
        using var stream = typeof(ProvincialConsultationBrowser).Assembly.GetManifestResourceStream(BridgeResource)
            ?? throw new InvalidOperationException("缺少咨询工单预检脚本。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    });

    private readonly ManualConsultationGate _manualGate = new();
    private ManualConsultationSubmission? _awaiting;
    private string? _confirmationKey;
    private bool _openingHandlingConfirmation;
    private bool _initialized;

    public bool IsPlatformOpen => _initialized && webView.Source is { } source &&
        ProvincialConsultationRoutes.IsPlatform(source);

    public bool IsLoginPage => IsPlatformOpen && webView.Source.AbsolutePath == ProvincialConsultationRoutes.Login;

    public bool IsNewFormOpen => IsPlatformOpen && webView.Source.AbsolutePath == ProvincialConsultationRoutes.Add;

    public event Action<string, string?>? SubmissionStatusChanged;
    public event Action? LoginPageChanged;
    public event Action<ManualConsultationSubmission, ConsultationSubmissionReceipt>? ReceiptReceived;
    public Func<ManualConsultationSubmission, bool>? BeforeSubmission { get; set; }

    public void ClearAuthorization()
    {
        _manualGate.Clear();
        _confirmationKey = null;
    }

    public ManualConsultationSubmission Authorize(ConsultationStage stage, ConsultationWorkbookRow row,
        string? number = null, string? confirmationKey = null, string? handlingId = null)
    {
        if (fixedStage is { } assigned && (assigned != stage || string.IsNullOrEmpty(confirmationKey)))
        {
            throw new InvalidOperationException("当前浏览器会话与工单步骤不一致。");
        }
        if (_awaiting is not null)
        {
            throw new InvalidOperationException("上一条提交仍在等待回执，请先核对网页结果。");
        }

        var source = webView.Source ?? throw new InvalidOperationException("请先打开对应的省平台表单。");
        var attempt = ManualConsultationSubmission.Prepare(stage, row, number, source, DateTimeOffset.Now, handlingId);
        audit.Write("授权本次网页提交", new { attempt.AttemptId, stage = stage.ToString(), attempt.ExcelRow,
            attempt.DraftKey, attempt.OrderNumber, attempt.ExpiresAt });
        _manualGate.Arm(attempt);
        _confirmationKey = confirmationKey;
        return attempt;
    }

    public async Task NavigateAsync(string route, CancellationToken cancellationToken)
    {
        if (!_initialized)
        {
            var profile = profileDirectory ?? Path.Combine(
                Services.ApplicationPaths.RootDirectory, "ProvincialConsultation", "WebView2");
            var core = webView.CoreWebView2;
            if (core is null)
            {
                var initialEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
                cancellationToken.ThrowIfCancellationRequested();
                await webView.EnsureCoreWebView2Async(initialEnvironment);
                core = webView.CoreWebView2 ?? throw new InvalidOperationException("省平台浏览器未能初始化。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            var environment = core.Environment;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            using (var loginStyle = typeof(ProvincialConsultationBrowser).Assembly.GetManifestResourceStream(
                       "TechSupportBatchSubmitter.Wpf.Consultation.compact-login.js")
                   ?? throw new InvalidOperationException("缺少登录面板样式。"))
            using (var reader = new StreamReader(loginStyle))
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(await reader.ReadToEndAsync(cancellationToken));
            }
            core.NavigationStarting += (_, args) =>
            {
                ClearAuthorization();
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                    !ProvincialConsultationRoutes.IsPlatform(uri))
                {
                    args.Cancel = true;
                }
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
                    ProvincialConsultationRoutes.IsPlatform(uri))
                {
                    core.Navigate(uri.AbsoluteUri);
                }
            };
            core.AddWebResourceRequestedFilter(
                "*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                if (Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) &&
                    IsRequestAllowed(uri, args.Request))
                {
                    return;
                }

                args.Response = environment.CreateWebResourceResponse(
                    null, 403, "Business request is not authorized",
                    $"Content-Type: text/plain\r\n{LocalBlockHeader}: blocked\r\n");
            };
            core.WebResourceResponseReceived += OnResponseReceived;
            core.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess && webView.Source is { } current &&
                    ProvincialConsultationRoutes.IsPlatform(current) &&
                    current.AbsolutePath is ProvincialConsultationRoutes.Login or ProvincialConsultationRoutes.Dashboard)
                {
                    LoginPageChanged?.Invoke();
                }
            };
            _initialized = true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var coreWebView = webView.CoreWebView2 ?? throw new InvalidOperationException("省平台浏览器未能初始化。");
        var destination = ProvincialConsultationRoutes.Address(route);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        var isPending = route.StartsWith(ProvincialConsultationRoutes.Orders + "/toInvite/", StringComparison.Ordinal);
        var endpoint = isPending ? ProvincialConsultationRoutes.Orders + "/toInvite/{办理标识}"
            : route.StartsWith(ProvincialConsultationRoutes.Orders + "/viewNew/", StringComparison.Ordinal)
                ? ProvincialConsultationRoutes.Orders + "/viewNew/{工单编号}" : route;
        var pageName = isPending ? "待办理工单页面" : route switch
        {
            ProvincialConsultationRoutes.Add => "工单发起页面",
            ProvincialConsultationRoutes.Login => "登录页面",
            ProvincialConsultationRoutes.Dashboard => "平台首页",
            _ => "工单详情页面"
        };
        var start = Stopwatch.GetTimestamp();
        var result = "未完成";
        var onDestination = false;

        void TrackNavigation(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            var matches = Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) && target == destination;
            if (!args.IsRedirected && matches) navigationId = args.NavigationId;
            if (args.NavigationId == navigationId) onDestination = matches;
        }

        void OnLoaded(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigationId)
            {
                return;
            }
            if (isPending && args.HttpStatusCode == 403)
            {
                loaded.TrySetException(new PendingAccessDeniedException(httpStatus: 403));
                return;
            }
            if (args.IsSuccess)
            {
                loaded.TrySetResult();
            }
            else
            {
                loaded.TrySetException(new InvalidOperationException("省平台页面未加载成功，请核对网络和登录状态。"));
            }
        }

        void OnDocumentReady(object? sender, CoreWebView2DOMContentLoadedEventArgs args)
        {
            // The pending form can be inspected once its document is ready; slow images need not finish.
            if (isPending && onDestination && args.NavigationId == navigationId)
            {
                loaded.TrySetResult();
            }
        }

        coreWebView.NavigationStarting += TrackNavigation;
        coreWebView.DOMContentLoaded += OnDocumentReady;
        coreWebView.NavigationCompleted += OnLoaded;
        try
        {
            coreWebView.Navigate(destination.AbsoluteUri);
            var limit = isPending ? 45 : 25;
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(limit), cancellationToken);
            result = "就绪";
        }
        catch (TimeoutException)
        {
            result = "超时";
            coreWebView.Stop();
            throw new TimeoutException($"{pageName}（GET）在 {(isPending ? 45 : 25)} 秒内未就绪。");
        }
        catch (OperationCanceledException)
        {
            result = "已取消";
            coreWebView.Stop();
            throw;
        }
        finally
        {
            coreWebView.NavigationStarting -= TrackNavigation;
            coreWebView.DOMContentLoaded -= OnDocumentReady;
            coreWebView.NavigationCompleted -= OnLoaded;
            audit.Write("省平台页面计时", new { page = pageName, endpoint, method = "GET", result,
                elapsedMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds });
        }
    }

    public Task OpenDetailAsync(string number, CancellationToken token) =>
        NavigateAsync(ProvincialConsultationRoutes.Detail(number), token);

    public Task<DetailPreview> VerifyDetailAsync(string number, CancellationToken token) =>
        CallAsync<DetailPreview>("verifyDetail", new { number }, token);

    public Task<NewFormPreview> PrepareNewAsync(ConsultationDraft draft, CancellationToken token) =>
        CallAsync<NewFormPreview>("prepareNew", draft, token);

    public Task<NewFormPreview> VerifyNewAsync(ConsultationDraft draft, CancellationToken token) =>
        CallAsync<NewFormPreview>("verifyNew", draft, token);

    public async Task<ProvincialIdentity?> ReadIdentityAsync(CancellationToken token) =>
        (await CallAsync<IdentityReadResult>("readIdentity", new { }, token)).Identity;

    public Task<MatchingRecipients> FindRecipientsAsync(string name, string senderId, CancellationToken token) =>
        CallAsync<MatchingRecipients>("findRecipients", new { name, senderId }, token);

    public Task<MatchingOrders> FindCreatedAsync(ConsultationDraft draft, string senderId, CancellationToken token,
        string? handlerId = null) =>
        CallAsync<MatchingOrders>("findCreated", new { draft, senderId, handlerId }, token);

    public Task<NewFormPreview> PrepareTransferAsync(
        ConsultationDraft draft, string senderId, ProvincialIdentity handler, CancellationToken token) =>
        CallAsync<NewFormPreview>("prepareNew", new { draft, senderId, handler }, token);

    public Task<PendingPreview> FindAssignedAsync(
        string number, ConsultationDraft draft, string senderId, string handlerId, CancellationToken token) =>
        CallAsync<PendingPreview>("findPending", new { number, draft, senderId, handlerId }, token);

    public Task<PendingPreview> FillAssignedAsync(
        PendingPreview pending, ConsultationDraft draft, string senderId, string handlerId, CancellationToken token) =>
        CallAsync<PendingPreview>("prepareHandling", new
        {
            pending.Number, pending.HandlingId, draft, senderId, handlerId
        }, token);

    public Task<NativeConfirmation> OpenCreateConfirmationAsync(ConsultationDraft draft, string senderId,
        ProvincialIdentity handler, CancellationToken token, bool batch = false)
    {
        ClearAuthorization();
        return CallAsync<NativeConfirmation>("openCreateConfirmation",
            new { draft, senderId, handlerId = handler.Id, key = Guid.NewGuid().ToString("N"), batch }, token);
    }

    public async Task<NativeConfirmation> OpenHandleConfirmationAsync(
        PendingPreview pending, ConsultationDraft draft, CancellationToken token, bool batch = false)
    {
        ClearAuthorization();
        _openingHandlingConfirmation = true;
        try
        {
            return await CallAsync<NativeConfirmation>("openHandleConfirmation",
                new { pending.Number, pending.HandlingId, draft, key = Guid.NewGuid().ToString("N"), batch }, token);
        }
        finally
        {
            _openingHandlingConfirmation = false;
        }
    }

    public Task<NativeConfirmation> RunBatchConfirmationAsync(string key, string? handlingId, CancellationToken token) =>
        CallAsync<NativeConfirmation>("runBatchConfirmation", new { key, handlingId }, token);

    public async Task FillLoginAsync(BoundCredential? credential, CancellationToken token)
    {
        if (!IsLoginPage)
        {
            throw new InvalidOperationException("请先打开省平台登录页。");
        }

        var data = JsonSerializer.Serialize(credential ?? new BoundCredential("", ""), Json);
        var script =
            $$"""
            (() => {
                if (location.origin !== "https://zcps.rlsbt.zj.gov.cn" || location.pathname !== "/yw/login") return false;
                const form = document.querySelector("#loginForm > .login_box #signupForm");
                const username = form?.querySelector('input[name="username"]');
                const password = form?.querySelector('input[name="password"][type="password"]');
                if (!username || !password) return false;
                const accountTab = [...document.querySelectorAll("#loginForm .loginSpanList")]
                    .find(tab => tab.textContent.trim() === "账户登录");
                if (form.getClientRects().length === 0) accountTab?.click();
                const credential = {{data}};
                if (credential.login || username.value !== credential.login) {
                    username.value = credential.login;
                    const captcha = form.querySelector('input[name="validateCode"]');
                    if (captcha) captcha.value = "";
                }
                password.value = credential.password;
                if (credential.login) form.querySelector('input[name="validateCode"]')?.focus();
                else username.focus();
                return true;
            })()
            """;

        token.ThrowIfCancellationRequested();
        var applied = await webView.CoreWebView2.ExecuteScriptAsync(script);
        if (applied != "true")
        {
            throw new InvalidOperationException("登录表单尚未就绪，请重新打开登录页。");
        }
    }

    private bool IsRequestAllowed(Uri uri, CoreWebView2WebResourceRequest request)
    {
        var method = request.Method;
        if (ProvincialConsultationRoutes.AllowsRequest(uri, method))
        {
            return true;
        }

        if (webView.Source is not { } source)
        {
            return false;
        }

        var now = DateTimeOffset.Now;
        if (ProvincialConsultationRoutes.IsPlatform(uri) && method == "POST" &&
            uri.AbsolutePath == ProvincialConsultationRoutes.CheckBeforeHandling)
        {
            return (_openingHandlingConfirmation &&
                source.AbsolutePath.StartsWith(ProvincialConsultationRoutes.Orders + "/toInvite/", StringComparison.Ordinal)) ||
                _manualGate.IsArmedFor(source, ConsultationStage.Handle, now);
        }

        if (!ProvincialConsultationRoutes.IsSubmissionRequest(uri, method))
        {
            return false;
        }

        var confirmation = request.Headers.Contains(ConfirmationHeader) ? request.Headers.GetHeader(ConfirmationHeader) : null;
        if (confirmation is not null) request.Headers.RemoveHeader(ConfirmationHeader);
        if (fixedStage is not null && (_confirmationKey is null || confirmation != _confirmationKey))
        {
            SubmissionStatusChanged?.Invoke("请从工具重新打开当前工单的确认框。", null);
            return false;
        }
        var attempt = _manualGate.Take(uri, method, source, now);
        _confirmationKey = null;
        if (attempt is null || _awaiting is not null)
        {
            SubmissionStatusChanged?.Invoke("网页提交已拦截，请先为当前工单授权。", null);
            return false;
        }

        try
        {
            audit.Write("确认网页写入请求", new { attempt.AttemptId, stage = attempt.Stage.ToString(),
                attempt.ExcelRow, attempt.DraftKey, attempt.OrderNumber });
            if (fixedStage is not null && BeforeSubmission?.Invoke(attempt) != true)
            {
                SubmissionStatusChanged?.Invoke("这条工单的进度或身份已变化，写入请求已拦截。", null);
                return false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SubmissionStatusChanged?.Invoke("日志目录不可写，本次提交已拦截。", null);
            return false;
        }

        _awaiting = attempt;
        SubmissionStatusChanged?.Invoke("请求已放行，正在等待平台回执。", attempt.OrderNumber);
        _ = ReportSlowResponseAsync(attempt);
        return true;
    }

    private async Task ReportSlowResponseAsync(ManualConsultationSubmission attempt)
    {
        await Task.Delay(TimeSpan.FromSeconds(45));
        if (_awaiting == attempt)
        {
            WriteFeedback("回执超时", new { attempt.AttemptId, attempt.ExcelRow, attempt.OrderNumber },
                "迟迟未获得回执，请先核对省平台结果，避免重复提交。", attempt.OrderNumber);
        }
    }

    private async void OnResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        if (_awaiting is not { } attempt || args.Response.Headers.Contains(LocalBlockHeader) ||
            !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
            !ProvincialConsultationRoutes.IsSubmissionRequest(uri, args.Request.Method))
        {
            return;
        }

        var httpStatus = args.Response.StatusCode;
        string? body = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            using var stream = await args.Response.GetContentAsync().WaitAsync(timeout.Token);
            if (stream is not null)
            {
                using var reader = new StreamReader(stream);
                var buffer = new char[65536];
                var count = await reader.ReadBlockAsync(buffer, timeout.Token);
                body = new string(buffer, 0, count);
            }
        }
        catch
        {
            // The response body may be unavailable after a navigation or timeout.
        }
        finally
        {
            _awaiting = null;
        }

        var receipt = ConsultationSubmissionReceipt.FromResponse(httpStatus, body, attempt.OrderNumber);
        var status = receipt.OrderNumber is { } number
            ? $"{receipt.Result}。工单编号 {number}。"
            : $"{receipt.Result}。请在省平台列表查看编号后核对。";
        WriteFeedback("收到平台回执", new { attempt.AttemptId, stage = attempt.Stage.ToString(),
            attempt.ExcelRow, receipt.HttpStatus, receipt.PlatformCode, receipt.OrderNumber, receipt.Result },
            status, receipt.OrderNumber);
        ReceiptReceived?.Invoke(attempt, receipt);
    }

    private void WriteFeedback(string action, object data, string status, string? number)
    {
        try
        {
            audit.Write(action, data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status += " 日志写入失败，请保留当前网页结果。";
        }

        SubmissionStatusChanged?.Invoke(status, number);
    }

    private async Task<T> CallAsync<T>(string command, object input, CancellationToken cancellationToken)
        where T : class
    {
        if (!_initialized || webView.Source is not { } uri || !ProvincialConsultationRoutes.IsPlatform(uri))
        {
            throw new InvalidOperationException("请先从左侧打开并登录省平台。");
        }

        var core = webView.CoreWebView2;
        var request = Guid.NewGuid().ToString("N");
        var sourceUri = uri;
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var source) ||
                source != sourceUri)
            {
                return;
            }

            try
            {
                var response = JsonSerializer.Deserialize<Reply<T>>(args.WebMessageAsJson, Json);
                if (response?.Request != request)
                {
                    return;
                }

                if (response.Value is { } value)
                {
                    completion.TrySetResult(value);
                }
                else
                {
                    completion.TrySetException(command == "prepareHandling" && response.ErrorKind == "handling-access-denied"
                        ? new PendingAccessDeniedException(platformCode: response.PlatformCode)
                        : new InvalidOperationException(response.Error ?? "页面预检未返回结果。"));
                }
            }
            catch (JsonException)
            {
                // The platform may use its own WebView messages.
            }
        }

        var script =
            $$"""
            (async () => {
                const request = {{JsonSerializer.Serialize(request)}};
                try {
                    const value = await ({{Bridge.Value}})(
                        {{JsonSerializer.Serialize(command)}}, {{JsonSerializer.Serialize(input, Json)}});
                    window.chrome.webview.postMessage({ request, value });
                } catch (error) {
                    window.chrome.webview.postMessage({
                        request, error: String(error?.message || "页面预检失败。"),
                        errorKind: error?.kind, platformCode: error?.platformCode
                    });
                }
            })()
            """;
        var start = Stopwatch.GetTimestamp();
        var result = "未完成";
        core.WebMessageReceived += OnMessage;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            await core.ExecuteScriptAsync(script).WaitAsync(deadline.Token);
            var response = await completion.Task.WaitAsync(deadline.Token);
            result = "完成";
            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            result = "超时";
            var operation = command switch
            {
                "readIdentity" => "登录身份读取（个人资料及人员目录）",
                "findPending" => "待办列表查询（POST list）",
                "findCreated" => "工单列表查询（POST list）",
                "prepareNew" => "发起表单预填",
                "prepareHandling" => "办理表单核对",
                "verifyDetail" => "平台详情核验",
                "openCreateConfirmation" => "发起确认预检",
                "openHandleConfirmation" => "办理确认预检（POST turnToCheck）",
                "runBatchConfirmation" => "平台提交确认",
                _ => $"平台操作 {command}"
            };
            throw new TimeoutException($"{operation}在 25 秒内未返回。");
        }
        finally
        {
            core.WebMessageReceived -= OnMessage;
            audit.Write("省平台调用计时", new { command, result,
                elapsedMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds });
        }
    }

    private sealed record Reply<T>(string Request, T? Value, string? Error, string? ErrorKind, string? PlatformCode);
    private sealed record IdentityReadResult(ProvincialIdentity? Identity);
}
