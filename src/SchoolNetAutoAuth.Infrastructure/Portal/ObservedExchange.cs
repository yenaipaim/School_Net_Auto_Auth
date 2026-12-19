namespace SchoolNetAutoAuth.Infrastructure.Portal;

/// <summary>
/// 录制期间观察到的一次网络交换。只保留判定协议所需的最小信息：
/// 方法、地址、内容类型、表单正文、状态码与重定向目标。
/// 正文中的凭据在提炼阶段被替换为占位符，不写入配置。
/// </summary>
public sealed class ObservedExchange
{
    public ObservedExchange(string method, string url, string? contentType = null, string? postData = null)
    {
        Method = method ?? string.Empty;
        Url = url ?? string.Empty;
        ContentType = contentType;
        PostData = postData;
    }

    public string Method { get; }
    public string Url { get; }
    public string? ContentType { get; }
    public string? PostData { get; }
    public int Status { get; set; }
    public string? Location { get; set; }
}
