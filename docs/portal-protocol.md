# 直连认证协议（HTTP Portal Profile）

本文描述 SchoolNetAutoAuth 2.2 新增的「直连认证」路径：从一次浏览器录制里提炼出可复现的表单提交，
用 `HttpClient` 直接完成认证，失败时自动回落到原有的 Playwright 录制重放。

## 为什么需要它

| 路径 | 典型耗时 | 说明 |
| --- | --- | --- |
| 浏览器录制重放 | 3–10 s | 启动 Edge + 逐步骤点击，受页面时序影响 |
| 直连（本页） | 0.8–2 s | 预热取会话 → 提交表单 → 复探联网，不启动浏览器 |

直连**不是**替换录制：录制仍是唯一入口，直连协议是录制过程的副产物。

## 支持范围

| 门户形态 | 支持 | 说明 |
| --- | --- | --- |
| A 纯表单 POST | ✅ | `application/x-www-form-urlencoded`，凭据明文提交 |
| B 前端加密 | ✅ 可配置 | 算法由协议数据描述（见「加密管线」），录制结束用凭据自动识别；识别不到时标记 `NeedsReview`，运行期明确失败并回落 |
| C token / JS 挑战 | ❌ | 依赖页面脚本生成签名，走浏览器路径 |
| D 两段式（登录 → 选套餐/开网） | ✅ | 登录成功后按同一 Cookie 会话提交 `DoWhat=OpenNet`，套餐名优先取录制到的 OpenNet 请求体里的 `Package` |
| 扫码 / 短信验证码 | ❌ | 动态人工流程，走浏览器路径 |
| 802.1X 等二次认证 | ❌ | 不在本工具范围内 |

## 数据模型

```jsonc
{
  "version": 2,
  "protocol": "HttpForm",              // Browser | HttpForm | HttpEncrypted | WebCc
  "packageName": null,                 // 两段式门户：优先取录制到的 OpenNet 请求 Package；点击文本仅兜底
  "loginUri": "http://2.2.2.2/eportal/portal/login",
  "method": "POST",
  "bodyFormat": "FormUrlEncoded",      // FormUrlEncoded | Json
  "fields": [
    { "name": "userAccount",  "source": "Username" },
    { "name": "userPassword", "source": "Password", "encryptorId": "none" },
    { "name": "wlanuserip",   "source": "Extracted" },
    { "name": "nasip",        "source": "Constant", "constantValue": "10.0.0.9" }
  ],
  "successRule": { "kind": "Status", "expectedStatus": 302 },
  "crypto": null,
  "warmupUris": ["http://2.2.2.2/eportal/index"],
  "needsReview": false
}
```

字段取值来源（`PortalValueSource`）：

| 来源 | 含义 |
| --- | --- |
| `Username` / `Password` | 运行时从 Windows 凭据管理器读取，**不落盘** |
| `ClientIp` / `Gateway` / `ClientMac` / `Ssid` | 运行时从本机网络与 WLAN 读取 |
| `Timestamp` | 当前 Unix 秒 |
| `Extracted` / `CsrfToken` | 从预热页隐藏字段或地址栏查询串里提取 |
| `Constant` | 协议常量（仅固化短纯字母或 0/1） |

成功判定（`PortalSuccessKind`）：

| 规则 | 判定 |
| --- | --- |
| `Status` | 响应码等于 `expectedStatus` |
| `JsonField` | 响应 JSON 的指定字段为 `0` / `true` / `"success"` |
| `RedirectHost` | `Location` 主机名命中 |
| `ProbeAfterPost` | 请求被受理（2xx/3xx），最终是否成功由联网复探决定 |

## 加密管线（不针对任何学校）

密码怎么变，是**数据**描述，不是代码：`PortalField.Cipher` 记录一条管线，由 `PortalCipherEngine` 通用执行。
新增一所学校只需要新的协议数据，不需要新的类。

```jsonc
{
  "name": "password",
  "source": "Password",
  "cipher": {
    "algorithm": "des-ecb",              // none|base64|md5|sha1|sha256|sha512|des-ecb|des-cbc|aes-ecb|aes-cbc|rsa-pkcs1|rsa-oaep
    "keyTemplate": "{username:-4}{username}12345678",   // 密钥材料模板
    "keyBytes": 8,                        // DES=8，AES=16/24/32
    "ivTemplate": null,                   // CBC 用
    "padding": "pkcs7",                   // pkcs7|none|zero
    "output": "hex-lower",                // hex-lower|hex-upper|base64
    "inputEncoding": "utf8",              // utf8|utf16le
    "salt": null                          // 哈希前的固定盐
  }
}
```

模板支持的占位符：`{username}`、`{password}`、`{timestamp}`、`{任意提取字段}`，
以及切片写法 `{username:4}`（前 4 字符）、`{username:-4}`（末 4 字符）。

账号的字面变换（前缀/后缀）用字段级 `prefix` / `suffix` 表达，例如门户要求提交 `"V"+账号`。

### 自动识别

录制结束时，如果发现密码值不是明文，会用你保存的凭据把明文跑一遍**候选管线**
（哈希系 MD5/SHA1/SHA256 × UTF-8/UTF-16LE × hex/base64，以及密钥由账号派生的 DES/AES 若干常见模板），
与录制到的值比对，命中即写进协议并清掉「待确认」。候选清单在 `PortalCipherCatalog`，属于通用组合而非某校专用。

识别不到时（例如带动态盐、时间戳签名），协议保持 `NeedsReview`：直连按钮置灰、自动模式回落浏览器，
日志写 `RecordingProfileSkipped message=password_encryption_unresolved`。此时可在协议 JSON 里手写 `cipher` 字段，
或把门户脚本片段发来补候选。

### 示例：某校 WebCC 门户（Auth.ashx）

它的脚本是 `DES.encrypt(pwd, Utf8(slice(-4)+user+"12345678"), ECB/PKCS7).ciphertext.toString()`，
账号还要加 `"V"` 前缀。落到数据上就是：

```jsonc
{ "name": "username", "source": "Username", "prefix": "V" },
{ "name": "password", "source": "Password",
  "cipher": { "algorithm": "des-ecb", "keyTemplate": "{username:-4}{username}12345678", "keyBytes": 8, "output": "hex-lower" } }
```

同一套能力对「MD5 加盐」「UTF-16LE 哈希」「AES-CBC + 固定 IV」「RSA 公钥」等写法同样成立。

## 运行时行为

1. 读取凭据 → 解析本机 IP/网关/MAC/SSID。
2. 预热：GET 登录地址（或 `warmupUris`），拿会话 Cookie 与隐藏字段。
3. 按 profile 组装并提交；`AllowAutoRedirect = false`，302 自行判定。
4. **开网（两段式门户）**：登录被接受后，用同一个 `CookieContainer` 提交 `{"DoWhat":"GetInfo"}`；
   若返回套餐列表，选择顺序是：**设置里显式填写的套餐名 → 唯一候选 → 录制信息**；录制信息优先取
   `followUps` 里 OpenNet 请求体的 `Package`（门户真正提交过的参数），其次是非弹窗文案的已存套餐名，
   最后才从点击文本推导，并跳过登录/注册及「知道了 / 是 / 否 / 取消 / OK」等瞬态弹窗按钮；
   都对不上时**绝不猜**，返回 `portal_package_required` 并把候选列给用户，由用户在「网络设置 → 套餐名」里
   选择别人账号实际拥有的套餐。旧版按「联通/学生/200M」关键词排序的启发式已删除——那是录制者自己的套餐，
   换账号就不成立。把「自动选择套餐」关掉时只认设置里填的那一个，没填就报 `portal_package_required`。
5. 复探用**两个 oracle** 交替进行：门户自己的在线状态与 HTTPS 探测地址。门户侧认三种信号：
   文案含「已上线/已开通/在线」、`Data.OIA` 中存在 `IP` 等于本机 `Data.IP` 的在线会话记录
   （真实门户在线时 `OIA` 里会有本机这一条；`OIA` 可能同时列出账号下其他设备，别的设备的 IP 或仅 `OIA` 非空
   都不代表本机已放行，且套餐列表仍会保留），或 `Data` 非空且没有待选套餐。已经是本机在线时不会发 OpenNet，直接判成功。
   任一条判定在线即视为成功；窗口默认 25 s（`PostAuthProbeWindow`，可设 5–60 s，且不超过认证总超时）。
4b. **新设备首次上线（Result=192）**：换账号后本机对新账号是一台新设备，`OpenNet` 会返回
   `{"Result":192,"Token":"…","Sec":<秒>,"Message":"新设备第一次上线…"}` 而不是 `true`。
   门户页面此时每秒 `POST {"DoWhat":"ReConnect","Token":<Token>}` 直到 `Result=true`（`"wait"` 继续等），
   窗口取 `Sec`（缺省 60 s，夹在 1–300 s），超时记 `portal_reconnect_timeout`，`false`/needLogin 记
   `portal_reconnect_failed` 或 `portal_session_lost`。旧版把 192 当成「需人工二次认证」直接返回，
   于是别人的账号第一次直连必然卡在最后一步。只有 192 且**没有 Token** 才按人工二次认证
   （`portal_needs_external_action`）处理。
6. 失败分类：`credentials_rejected`（密码错，不回落）、`device_limit` / `phone_verification`（需人工）、
   `portal_protocol_failed` / `portal_crypto_failed` / `portal_context_missing`（回落浏览器并计数）。

### 浏览器路径的页面状态识别（2.4.2）

门户在会话仍有效时不会再显示登录框，Playwright 回放因此不能一进页面就硬等账号/密码框。打开认证地址后先轮询
可见文本与账号/密码框可见性，识别出当前屏：

- **本机已上线**（`本机已上线 / Now is online`、`下线本机 / Take me Offline`）：直接判定成功，不等待登录框。
- **同时上线数量达到限制**：返回 `ExternalActionRequired / device_limit`，提示先下线其他设备；它优先于「已上线」判断，
  避免上限提示里的“已上线IP”误判为成功。
- **套餐选择**（`请选择要使用的网络套餐 / Please select the Package you want to use`）：跳过账号密码填写和登录按钮，
  直接重放套餐点击；套餐名仍按上面的录制规则。
- **登录表单**（账号与密码框同时可见）：保持原流程，填写凭据并重放录制步骤。

重放时「知道了 / 是 / 否 / 取消 / OK」等瞬态弹窗按钮直接跳过（点了取消还可能把已发起的开网取消掉）；
登录按钮等待 5 s 仍不存在则视为已越过登录步骤并跳过。每一步点击后以及最终等待窗口内，都同时检测页面状态、
外网探测与设备限制/手机验证弹窗，出现「本机已上线」或探测在线即判成功。

失败原因码：

| ReasonCode | 含义 | 是否回落 |
| --- | --- | --- |
| `portal_profile_missing` | 还没抓取直连协议 | 是 |
| `portal_profile_unsupported` | 协议描述不完整或字段重复 | 是 |
| `portal_context_missing` | 缺少运行期环境值（IP/MAC/隐藏字段） | 是 |
| `portal_crypto_failed` | 加密器未知或公钥无法解析 | 是 |
| `credentials_rejected` | 门户明确拒绝凭据 | 否 |
| `portal_protocol_failed` | 请求失败、超时或响应不符 | 是 |
| `connectivity_not_restored` | 门户接受但复探仍不通 | 是 |
| `portal_package_required` | 门户要求选套餐，但设置里没填且关掉了自动选择 | 否（需人工） |
| `portal_package_rejected` | 门户拒绝了提交的套餐名 | 是 |
| `portal_opennet_failed` | 开网请求返回失败 | 是 |
| `portal_session_lost` | 开网阶段发现会话失效（需要重新登录） | 是 |
| `portal_needs_external_action` | 门户要求扫码/二次确认等页面动作 | 否（需人工） |
| `device_limit` | 门户提示「同时登录数已达上限」一类设备限制（开网阶段常见） | 否（需人工下线其它设备） |
| `portal_still_offline` | 门户接受登录（可能也开了网），窗口内两种探测都没通 | 录制里除登录外还有点击时才回落 |
| `portal_reconnect_timeout` | 新设备首次上线：OpenNet 返回 192，ReConnect 轮询到 `Sec` 窗口结束仍未放行 | 录制里除登录外还有点击时才回落 |
| `portal_reconnect_failed` | 新设备首次上线：ReConnect 返回明确失败（如设备激活失败） | 录制里除登录外还有点击时才回落 |
| `phone_verification` | 门户提示「套餐上线失败(须要验证手机)…」，需用绑定手机号完成运营商验证 | 否（需人工） |

## 三种认证方式

| 模式 | 行为 |
| --- | --- |
| 自动（默认） | 有协议时先直连，协议层失败回落浏览器；连续 2 次协议失败后本次运行不再尝试直连。回落只在「浏览器还有事可做」时发生：录制的点击序列里除登录外还有别的步骤 |
| 直连 | 只走直连，失败直接报告，不打开浏览器（排查用） |
| 浏览器 | 与 2.1.0 完全一致 |

网络设置页的「认证方式」三段按钮点击即写盘，下一次认证生效；直连连续失败会在卡片里出现琥珀提示条与「重试直连」。

网络设置页另有「套餐（登录后开网用）」与「自动选择套餐」：前者填门户要求的那一个套餐名（例如 `学生-联通-200M`），
后者决定挑不到显式名字时是否允许按「唯一候选 / 录制」自动挑（不再按关键词猜）。设置文件 schema 升到 10，新增
`portalPackageName` / `autoSelectPackage` / `postAuthProbeWindow`，升级时自动补默认值（空、开、25 s）。

## 如何重新抓取

1. 网络设置页确认认证地址 → 录制页点「开始录制」。
2. 照常完成一次人工认证 → 停止录制。
3. 录制页会显示「已识别直连协议」；若识别不到，会显示「仅浏览器重放」。
4. 门户改版后重复以上步骤即可覆盖旧协议。

## 隐私

- 直连协议只保存字段名、来源、登录地址、公钥/盐等公开材料。
- **不保存**账号、密码、Cookie、会话令牌、真实 IP/MAC/SSID。
- 录制期间观察到的表单正文只用于内存中提炼，凭据立即被替换为占位符；不写日志、不落盘。
- 日志新增 `portal_attempt` / `portal_success` / `portal_fail` / `portal_fallback` / `portal_mode_changed`，
  只含模式、路径、耗时与原因码。

## 采样与验收

用手工或脚本各采样 50 次（首次断网、已在线重复点、冷启动、网络抖动后各一批），统计：

- 协议成功率（提交被门户接受）
- 端到端成功率（复探通过）
- p50 / p95 耗时
- 失败原因码分布

`scripts/measure-portal.ps1` 会从 `%LOCALAPPDATA%\SchoolNetAutoAuth\SchoolNetAutoAuth.log` 聚合这些数字并给出 Wilson 区间。
样本少于 30 次时不要把结果写成结论。
