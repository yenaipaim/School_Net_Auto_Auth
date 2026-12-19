using System.Text.Json;
using Microsoft.Playwright;
using SchoolNetAutoAuth.Core.Configuration;
using SchoolNetAutoAuth.Core.Contracts;
using SchoolNetAutoAuth.Infrastructure.Portal;

namespace SchoolNetAutoAuth.Infrastructure.Automation;

public sealed class PlaywrightActionRecorder(EdgeSessionFactory sessions, LocatorResolver resolver) : IActionRecorder
{
    private readonly object _sync = new();
    private readonly List<RecordedClickStep> _clicks = [];
    private readonly List<ObservedExchange> _exchanges = [];
    private TaskCompletionSource<ElementDescriptor>? _singleCapture;
    private RecordedCredentialLocators? _credentials;
    private int _pageCounter;
    private volatile bool _sequenceActive;
    private readonly TaskCompletionSource _recordingFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IProgress<RecorderStep>? _progress;

    /// <summary>录制结束时没有提炼出直连协议的原因，供上层写日志排查。</summary>
    public string? LastProfileSkipReason { get; private set; }

    /// <summary>本次录制观察到的网络交换快照，供上层做密码算法指纹比对。</summary>
    public IReadOnlyList<ObservedExchange> LastExchanges { get; private set; } = [];

    public async Task<RecordedClickSequence> RecordAsync(RecorderRequest request, IProgress<RecorderStep> progress, CancellationToken cancellationToken)
    {
        _progress = progress;
        await using var session = await sessions.LaunchAsync(EdgeSessionMode.Recording, cancellationToken);
        var page = session.Context.Pages.FirstOrDefault() ?? await session.Context.NewPageAsync();
        var pageKey = $"page-{Interlocked.Increment(ref _pageCounter)}";
        await AttachPageAsync(page, pageKey);
        session.Context.Page += (_, newPage) => _ = AttachPageSafelyAsync(newPage, $"page-{Interlocked.Increment(ref _pageCounter)}");
        await page.GotoAsync(request.PortalUri.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded }).WaitAsync(cancellationToken);

        var username = await CaptureCredentialAsync(page, progress, "username", "请在 Edge 中点击账号输入框。", cancellationToken);
        var password = await CaptureCredentialAsync(page, progress, "password", "请在 Edge 中点击密码输入框。", cancellationToken);
        _credentials = new(username, password, pageKey, NormalizeUrl(page.Url));

        progress.Report(new("click-sequence", "请按正常认证流程点击页面控件；完成后回到软件点击“结束录制”。"));
        _sequenceActive = true;
        foreach (var activePage in session.Context.Pages)
            await ArmSequenceAsync(activePage);
        try
        {
            var stopTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            var completed = await Task.WhenAny(stopTask, _recordingFailure.Task);
            if (completed == _recordingFailure.Task) await _recordingFailure.Task;
            await stopTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && _credentials is not null)
        {
            lock (_sync)
            {
                var exchanges = _exchanges.ToArray();
                var ordered = _clicks.OrderBy(x => x.Order).ToArray();
                var profile = PortalProfileCapturer.TryBuild(exchanges, out var skipReason);
                LastProfileSkipReason = skipReason;
                LastExchanges = exchanges;
                // 套餐名优先取录制到的 OpenNet 请求体里的 Package（门户真正提交的参数）；
                // 点击文本里会混进登录、弹窗的「知道了 / 是 / 否」，只作为最后兜底。
                if (profile is not null)
                {
                    var package = PortalPackageSelector.DeriveRecorded(
                        profile.FollowUps, profile.PackageName, ordered.Select(step => step.Description));
                    if (!string.IsNullOrEmpty(package)) profile = profile with { PackageName = package };
                }

                return new RecordedClickSequence(
                    1,
                    DateTimeOffset.UtcNow,
                    _credentials,
                    ordered,
                    profile);
            }
        }
        throw new OperationCanceledException(cancellationToken);
    }

    private async Task<RecordedLocator> CaptureCredentialAsync(IPage page, IProgress<RecorderStep> progress, string key, string message, CancellationToken cancellationToken)
    {
        progress.Report(new(key, message));
        _singleCapture = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await page.EvaluateAsync("window.__schoolNetCaptureMode = 'single'; window.__schoolNetCaptureArmed = true;");
        var descriptor = await _singleCapture.Task.WaitAsync(cancellationToken);
        foreach (var candidate in LocatorCandidateFactory.CreateCandidates(descriptor))
            if (await resolver.IsUniqueAsync(page, candidate)) return candidate;
        throw new InvalidDataException("无法为输入框生成唯一定位规则。");
    }

    private async Task AttachPageAsync(IPage page, string pageKey)
    {
        AttachNetworkCapture(page);
        await page.ExposeFunctionAsync("schoolNetCapture", new Func<JsonElement, Task>(value => CaptureAsync(page, pageKey, value)));
        var script = CaptureScript.Replace("__PAGE_KEY__", JsonSerializer.Serialize(pageKey));
        await page.AddInitScriptAsync(script);
        try { await page.EvaluateAsync(script); } catch (PlaywrightException) { }
        page.DOMContentLoaded += async (_, _) =>
        {
            if (_sequenceActive) await ArmSequenceAsync(page);
        };
        if (_sequenceActive) await ArmSequenceAsync(page);
    }

    /// <summary>
    /// 录制期旁路抓取网络交换，供停止录制时提炼直连协议。
    /// 只读方法/地址/表单正文/状态码，不读响应体，避免把页面数据留在内存里。
    /// </summary>
    private void AttachNetworkCapture(IPage page)
    {
        page.Request += (_, request) => RecordRequest(request);
        page.Response += (_, response) => RecordResponse(response);
    }

    private void RecordRequest(IRequest request)
    {
        try
        {
            var contentType = request.Headers.TryGetValue("content-type", out var value) ? value : null;
            var exchange = new ObservedExchange(request.Method, request.Url, contentType, request.PostData);
            lock (_sync) _exchanges.Add(exchange);
        }
        catch (PlaywrightException)
        {
            // 抓取失败不影响录制本身。
        }
    }

    private void RecordResponse(IResponse response)
    {
        try
        {
            lock (_sync)
            {
                var exchange = _exchanges.LastOrDefault(item => item.Status == 0
                    && string.Equals(item.Url, response.Url, StringComparison.Ordinal));
                if (exchange is null) return;
                exchange.Status = response.Status;
                exchange.Location = response.Headers.TryGetValue("location", out var location) ? location : null;
            }
        }
        catch (PlaywrightException)
        {
            // 同上：抓取是附加能力。
        }
    }

    private async Task AttachPageSafelyAsync(IPage page, string pageKey)
    {
        try { await AttachPageAsync(page, pageKey); }
        catch (Exception ex) { _recordingFailure.TrySetException(ex); }
    }

    private async Task CaptureAsync(IPage page, string pageKey, JsonElement value)
    {
        try
        {
            var descriptor = JsonSerializer.Deserialize<ElementDescriptor>(value.GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (descriptor is null) return;
            descriptor = descriptor with { PageKey = pageKey, Url = page.Url };
            if (string.Equals(descriptor.TagName, "input", StringComparison.OrdinalIgnoreCase) || string.Equals(descriptor.Role, "textbox", StringComparison.OrdinalIgnoreCase))
            {
                _singleCapture?.TrySetResult(descriptor);
                return;
            }
            if (!RecordedClickFilter.ShouldReplay(descriptor)) return;
            RecordedLocator? selected = null;
            foreach (var candidate in LocatorCandidateFactory.CreateCandidates(descriptor))
            {
                if (await resolver.IsUniqueAsync(page, candidate)) { selected = candidate; break; }
            }
            if (selected is null)
            {
                _progress?.Report(new("click-skipped", "已跳过无法唯一定位的页面控件；请继续点击可操作按钮。"));
                return;
            }
            lock (_sync) _clicks.Add(new RecordedClickStep(_clicks.Count + 1, pageKey, NormalizeUrl(page.Url), selected, Describe(descriptor)));
        }
        catch (Exception ex) { _recordingFailure.TrySetException(ex); throw; }
    }

    private static async Task ArmSequenceAsync(IPage page)
    {
        try { await page.EvaluateAsync("window.__schoolNetCaptureMode = 'sequence'; window.__schoolNetCaptureArmed = true;"); }
        catch (PlaywrightException) { }
    }

    private static string Describe(ElementDescriptor descriptor)
    {
        var value = string.IsNullOrWhiteSpace(descriptor.AccessibleName) ? descriptor.TagName : descriptor.AccessibleName;
        value = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value[..Math.Min(80, value.Length)];
    }

    private static string NormalizeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        return new UriBuilder(uri) { Query = string.Empty, Fragment = string.Empty }.Uri.ToString().TrimEnd('/');
    }

    private const string CaptureScript = """
        (() => {
          if (window.__schoolNetCaptureInstalled) return;
          window.__schoolNetCaptureInstalled = true;
          window.__schoolNetCaptureArmed = false;
          window.__schoolNetCaptureMode = 'single';
        const buildCssPath = element => {
          if (element.id) return '#' + CSS.escape(element.id);
          const stable = ['data-testid','data-test','data-action','name','aria-label']
            .map(name => [name, element.getAttribute(name)])
            .find(pair => pair[1]);
          if (stable) return element.tagName.toLowerCase() + '[' + stable[0] + '="' + CSS.escape(stable[1]) + '"]';
          const parts = [];
          let current = element;
          while (current && current.nodeType === 1 && current !== document.body) {
            let part = current.tagName.toLowerCase();
            const classes = Array.from(current.classList || []).filter(Boolean).slice(0, 2);
            if (classes.length) part += classes.map(value => '.' + CSS.escape(value)).join('');
            const siblings = current.parentElement ? Array.from(current.parentElement.children).filter(x => x.tagName === current.tagName) : [];
            if (siblings.length > 1) part += ':nth-of-type(' + (siblings.indexOf(current) + 1) + ')';
            parts.unshift(part);
            current = current.parentElement;
          }
          return parts.join(' > ');
        };
        document.addEventListener('click', async event => {
          if (!window.__schoolNetCaptureArmed) return;
            const raw = event.target instanceof Element ? event.target : null;
            const e = raw?.closest('input,button,a,select,textarea,[role="button"],[role="link"],[onclick],[tabindex]:not([tabindex="-1"]),label') || raw;
            if (!e) return;
            const label = e.labels && e.labels.length ? Array.from(e.labels).map(x => x.innerText).join(' ') : null;
            const role = e.getAttribute('role') || ({BUTTON:'button',A:'link',INPUT:e.type==='checkbox'?'checkbox':'textbox',SELECT:'combobox'})[e.tagName] || null;
            const cssPath = buildCssPath(e);
            event.preventDefault(); event.stopImmediatePropagation();
            await window.schoolNetCapture({ tagName:e.tagName.toLowerCase(), role, accessibleName:e.getAttribute('aria-label') || (e.tagName==='BUTTON'||e.tagName==='A' ? e.innerText : null), label, placeholder:e.getAttribute('placeholder'), text:(e.tagName==='BUTTON'||e.tagName==='A' ? e.innerText : null), cssPath, pageKey:__PAGE_KEY__, url:location.href });
            if (window.__schoolNetCaptureMode === 'single') { window.__schoolNetCaptureArmed = false; return; }
            window.__schoolNetCaptureArmed = false;
            e.click();
            setTimeout(() => { window.__schoolNetCaptureArmed = true; }, 0);
          }, true);
        })();
        """;
}
