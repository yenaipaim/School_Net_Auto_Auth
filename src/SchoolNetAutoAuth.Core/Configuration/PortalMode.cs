namespace SchoolNetAutoAuth.Core.Configuration;

/// <summary>
/// 认证路径选择。
/// <para>Auto：优先直连，失败后在同一轮尝试内回落浏览器（默认值，保证成功率不低于仅浏览器）。</para>
/// <para>Http：只走直连，失败即报告，不打开浏览器（排查与强制场景）。</para>
/// <para>Browser：与 2.1.0 行为完全一致，只做录制重放。</para>
/// </summary>
public enum PortalMode
{
    Auto,
    Http,
    Browser
}
