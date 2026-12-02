namespace TechSupportBatchSubmitter.Core.Consultation;

public static class ProvincialConsultationRoutes
{
    public const string Host = "zcps.rlsbt.zj.gov.cn";
    public const string Login = "/yw/login";
    public const string Dashboard = "/yw/index";
    public const string Orders = "/yw/mould/workOrderOutNew";
    public const string Add = Orders + "/add";
    public const string List = Orders + "/list";
    public const string Submit = Orders + "/submitWorkOrderAndInvite";
    public const string CheckBeforeHandling = Orders + "/turnToCheck";

    public static Uri Address(string route) => new($"https://{Host}{route}");

    public static bool IsPlatform(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0;

    public static bool IsOrderNumber(string number) =>
        number.Length == 13 && number.All(char.IsAsciiDigit);

    public static bool IsHandlingId(string? value) =>
        value is { Length: 32 } && value.All(char.IsAsciiDigit);

    public static string Pending(string handlingId) => IsHandlingId(handlingId)
        ? Orders + "/toInvite/" + handlingId
        : throw new ArgumentException("省平台待办记录缺少有效的办理标识。", nameof(handlingId));
    public static string Detail(string number) => OrderRoute("/viewNew/", number);

    public static bool IsSubmissionRequest(Uri uri, string method) =>
        method == "POST" && IsPlatform(uri) && uri.AbsolutePath == Submit;

    // The platform serves authenticated reads by POST. The manual business request uses a separate one-shot gate.
    public static bool AllowsRequest(Uri uri, string method)
    {
        if (!IsPlatform(uri))
        {
            return method is "GET" or "HEAD";
        }

        var path = uri.AbsolutePath;
        return method switch
        {
            "GET" or "HEAD" => !path.StartsWith("/yw/mould/", StringComparison.OrdinalIgnoreCase) ||
                IsReadOnlyOrderPage(path),
            "POST" => path is Login or List or (Orders + "/getExplain") or (Orders + "/inviteList") or
                "/yw/system/user/selectUserListOfProStep",
            _ => false
        };
    }

    private static bool IsReadOnlyOrderPage(string path)
    {
        if (path is Orders or Add)
        {
            return true;
        }

        var separator = path.LastIndexOf('/');
        var prefix = path[..separator];
        var argument = path[(separator + 1)..];
        return prefix switch
        {
            Orders + "/toInvite" => IsHandlingId(argument),
            Orders + "/viewNew" => IsOrderNumber(argument),
            Orders + "/selectUserTree" => argument == "-1" ||
                argument.Length > 0 && argument.All(char.IsAsciiDigit),
            _ => false
        };
    }

    private static string OrderRoute(string action, string number)
    {
        if (!IsOrderNumber(number))
        {
            throw new ArgumentException("请输入 13 位省平台工单编号。", nameof(number));
        }
        return Orders + action + number;
    }
}
