<#
.SYNOPSIS
    从运行日志里聚合直连认证的成功率与耗时，给出 Wilson 95% 置信区间。

.DESCRIPTION
    读取 %LOCALAPPDATA%\SchoolNetAutoAuth\SchoolNetAutoAuth.log，统计
    portal_attempt / portal_success / portal_fail / portal_fallback 事件。
    可选 -Launch 每轮调用一次主程序触发手动认证（需要主程序正在以托盘方式驻留）。

.PARAMETER Count
    计划采样轮数；只影响 -Launch 行为与提示，统计始终基于日志里已有的记录。

.PARAMETER LogPath
    日志路径，默认 %LOCALAPPDATA%\SchoolNetAutoAuth\SchoolNetAutoAuth.log。

.PARAMETER ExePath
    主程序路径，默认 %LOCALAPPDATA%\Programs\SchoolNetAutoAuth\SchoolNetAutoAuth.exe。

.PARAMETER Launch
    每轮启动一次主程序触发「立即认证」。程序为单实例，重复启动只会唤起已有实例。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\measure-portal.ps1
    powershell -ExecutionPolicy Bypass -File scripts\measure-portal.ps1 -Launch -Count 50
#>
[CmdletBinding()]
param(
    [int]$Count = 50,
    [string]$LogPath = (Join-Path $env:LOCALAPPDATA 'SchoolNetAutoAuth\SchoolNetAutoAuth.log'),
    [string]$ExePath = (Join-Path $env:LOCALAPPDATA 'Programs\SchoolNetAutoAuth\SchoolNetAutoAuth.exe'),
    [switch]$Launch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-WilsonInterval {
    param([int]$Successes, [int]$Total, [double]$Z = 1.96)
    if ($Total -le 0) { return @{ Low = 0.0; High = 0.0 } }
    $p = $Successes / $Total
    $denominator = 1 + ($Z * $Z / $Total)
    $center = ($p + ($Z * $Z) / (2 * $Total)) / $denominator
    $margin = ($Z * [math]::Sqrt(($p * (1 - $p) / $Total) + ($Z * $Z) / (4 * $Total * $Total))) / $denominator
    return @{
        Low  = [math]::Max(0.0, $center - $margin)
        High = [math]::Min(1.0, $center + $margin)
    }
}

function Get-FieldValue {
    param([string]$Line, [string]$Name)
    $match = [regex]::Match($Line, "$Name=([^\s]+)")
    if ($match.Success) { return $match.Groups[1].Value }
    return $null
}

if (-not (Test-Path -LiteralPath $LogPath)) {
    Write-Host "找不到日志：$LogPath" -ForegroundColor Yellow
    Write-Host "先启动一次「校园网自动认证」并执行认证，再回来采样。" -ForegroundColor Yellow
    exit 1
}

if ($Launch) {
    if (-not (Test-Path -LiteralPath $ExePath)) {
        Write-Host "找不到主程序：$ExePath（用 -ExePath 指定）" -ForegroundColor Yellow
        exit 1
    }
    Write-Host "开始 $Count 轮采样，每轮间隔 8 秒…" -ForegroundColor Cyan
    for ($i = 1; $i -le $Count; $i++) {
        Write-Host ("  第 {0}/{1} 轮" -f $i, $Count)
        Start-Process -FilePath $ExePath -ArgumentList '--authenticate-now' -ErrorAction SilentlyContinue | Out-Null
        Start-Sleep -Seconds 8
    }
}

$lines = Get-Content -LiteralPath $LogPath
$attempts = @()
$successes = 0
$failures = 0
$fallbacks = 0
$reasons = @{}

foreach ($line in $lines) {
    if ($line -match 'event=PortalAttempt') {
        $elapsed = Get-FieldValue -Line $line -Name 'elapsedMs'
        $protocol = Get-FieldValue -Line $line -Name 'protocol'
        if ($elapsed) {
            $attempts += [pscustomobject]@{ ElapsedMs = [int]$elapsed; Protocol = $protocol }
        }
        continue
    }
    if ($line -match 'event=PortalSuccess') {
        $successes++
        continue
    }
    if ($line -match 'event=PortalFail') {
        $failures++
        $reason = Get-FieldValue -Line $line -Name 'reason'
        if ($reason) {
            if ($reasons.ContainsKey($reason)) { $reasons[$reason]++ } else { $reasons[$reason] = 1 }
        }
        continue
    }
    if ($line -match 'event=PortalFallback') { $fallbacks++ }
}

$total = $successes + $failures
Write-Host ""
Write-Host "==== 直连认证采样 ====" -ForegroundColor Cyan
Write-Host ("尝试记录：{0}" -f $attempts.Count)
Write-Host ("成功 / 失败：{0} / {1}" -f $successes, $failures)

if ($total -gt 0) {
    $interval = Get-WilsonInterval -Successes $successes -Total $total
    $rate = [math]::Round(100.0 * $successes / $total, 2)
    Write-Host ("成功率：{0}%（Wilson 95% 区间 {1}% – {2}%）" -f $rate,
        [math]::Round(100.0 * $interval.Low, 1), [math]::Round(100.0 * $interval.High, 1))
    if ($total -lt 30) {
        Write-Host "样本少于 30 次，区间过宽，暂不作为结论。" -ForegroundColor Yellow
    }
} else {
    Write-Host "日志里还没有认证结果记录。" -ForegroundColor Yellow
}

if ($attempts.Count -gt 0) {
    $sorted = $attempts | Sort-Object ElapsedMs
    $p50 = $sorted[[int]([math]::Floor($sorted.Count * 0.5))]
    $p95 = $sorted[[math]::Min($sorted.Count - 1, [int]([math]::Floor($sorted.Count * 0.95)))]
    Write-Host ("耗时 p50：{0} ms，p95：{1} ms" -f $p50.ElapsedMs, $p95.ElapsedMs)

    $byProtocol = $attempts | Group-Object Protocol | Sort-Object Count -Descending
    foreach ($group in $byProtocol) {
        $name = if ($group.Name) { $group.Name } else { 'unknown' }
        Write-Host ("  路径 {0}：{1} 次" -f $name, $group.Count)
    }
}

Write-Host ("回落次数：{0}" -f $fallbacks)
if ($reasons.Count -gt 0) {
    Write-Host "失败原因分布："
    foreach ($key in ($reasons.Keys | Sort-Object { -$reasons[$_] })) {
        Write-Host ("  {0}：{1} 次" -f $key, $reasons[$key])
    }
}
