using System.Net;
using System.Text.Json;
using SchoolNetAutoAuth.Core.Configuration;

namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 从门户给出的套餐里挑一个要提交的：显式设置 → 唯一候选 → 录制到的套餐名。
/// 绝不按关键词猜：别人的账号可选套餐和「学生-联通-200M」未必一样，猜错就会卡在最后一步。
/// 纯函数，方便单独覆盖各种套餐命名。
/// </summary>
public static class PortalPackageSelector
{
    /// <summary>返回 null 表示无法唯一确定（没有候选，或多个候选都对不上设置和录制）。</summary>
    public static string? Select(
        IReadOnlyList<string> candidates,
        string? preferred = null,
        string? recorded = null)
    {
        if (candidates is not { Count: > 0 }) return null;

        var byPreference = Match(candidates, preferred);
        if (byPreference is not null) return byPreference;

        if (candidates.Count == 1) return candidates[0];

        return Match(candidates, recorded);
    }

    private static readonly string[] LoginTokens = ["登录", "登陆", "login", "sign in", "signin", "注册", "register"];

    // 门户弹窗（Antd Modal / um.confirm / um.info）的确认、取消、关闭按钮。它们不是套餐，录到也不能当套餐名重放。
    private static readonly HashSet<string> TransientLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "知道了", "我知道了", "明白", "明白了", "确定", "确认", "是", "否", "取消", "关闭", "好的", "好",
        "不用了", "稍后", "ok", "okay", "yes", "no", "cancel", "close", "confirm", "got it", "i know",
        "later", "not now"
    };

    /// <summary>
    /// 从录制到的后续请求里读出门户真正提交过的 OpenNet 套餐名。
    /// 这比从点击文本推测可靠：点击里混着登录、提示弹窗（知道了/是/否），而请求体里的 Package 就是门户接受的参数。
    /// </summary>
    public static string? DeriveFromFollowUps(IEnumerable<PortalFollowUp>? followUps)
    {
        string? candidate = null;
        if (followUps is null) return null;

        foreach (var followUp in followUps)
        {
            if (string.IsNullOrWhiteSpace(followUp.Body)) continue;
            var package = TryReadOpenNetPackage(followUp);
            if (!string.IsNullOrWhiteSpace(package) && !IsTransientClickLabel(package)) candidate = package.Trim();
        }

        return candidate;
    }

    /// <summary>录制来源的套餐名：先信 OpenNet 请求体，再信非弹窗文案的已存值，最后才从点击里推。</summary>
    public static string? DeriveRecorded(
        IEnumerable<PortalFollowUp>? followUps,
        string? storedPackage,
        IEnumerable<string>? clickDescriptions)
    {
        var fromRequest = DeriveFromFollowUps(followUps);
        if (fromRequest is not null) return fromRequest;

        var stored = storedPackage?.Trim();
        if (!string.IsNullOrEmpty(stored) && stored.Length <= 64 && !IsLoginClickLabel(stored)) return stored;

        return DeriveFromClicks(clickDescriptions ?? []);
    }

    private static string? TryReadOpenNetPackage(PortalFollowUp followUp)
    {
        var body = followUp.Body!.Trim();
        if (followUp.BodyFormat == PortalBodyFormat.Json || body.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var action = ReadProperty(root, "DoWhat") ?? ReadProperty(root, "Action");
                if (!string.Equals(action, "OpenNet", StringComparison.OrdinalIgnoreCase)) return null;
                return ReadProperty(root, "Package") ?? ReadProperty(root, "PackageName");
            }
            catch (JsonException)
            {
                return null;
            }
        }

        string? doWhat = null;
        string? package = null;
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0) continue;
            var key = WebUtility.UrlDecode(pair[..separator]);
            var value = WebUtility.UrlDecode(pair[(separator + 1)..].Replace('+', ' '));
            if (string.Equals(key, "DoWhat", StringComparison.OrdinalIgnoreCase)) doWhat = value;
            else if (string.Equals(key, "Package", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "PackageName", StringComparison.OrdinalIgnoreCase)) package = value;
        }

        return string.Equals(doWhat, "OpenNet", StringComparison.OrdinalIgnoreCase) ? package : null;
    }

    private static string? ReadProperty(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String) return property.Value.GetString();
        }
        return null;
    }

    /// <summary>登录、注册或弹窗确认/取消类点击，不是套餐名。</summary>
    public static bool IsLoginClickLabel(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return true;
        var text = description.Trim();
        return LoginTokens.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase))
            || IsTransientClickLabel(text);
    }

    public static bool IsTransientClickLabel(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        var parts = description.Trim().TrimEnd('!', '！', '.', '。').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 && parts.All(part => TransientLabels.Contains(part));
    }

    /// <summary>
    /// 从录制的点击文本里推导套餐名：登录之外的最后一次点击，通常就是「选套餐/开网」那一步。
    /// 推导不出来时返回 null，由调用方展示候选项让用户决定。
    /// </summary>
    public static string? DeriveFromClicks(IEnumerable<string> descriptions)
    {
        string? candidate = null;
        foreach (var description in descriptions)
        {
            var text = description?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > 32) continue;
            if (IsLoginClickLabel(text)) continue;
            candidate = text;
        }

        return candidate;
    }

    /// <summary>先精确匹配，再忽略大小写与首尾空格匹配，最后才允许「包含」匹配；包含匹配命中多个候选时视为无法确定。</summary>
    private static string? Match(IReadOnlyList<string> candidates, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted)) return null;
        var trimmed = wanted.Trim();

        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate, wanted, StringComparison.Ordinal)) return candidate;
        }

        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)) return candidate;
        }

        string? partial = null;
        foreach (var candidate in candidates)
        {
            if (!candidate.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) continue;
            if (partial is not null) return null;
            partial = candidate;
        }

        return partial;
    }
}
