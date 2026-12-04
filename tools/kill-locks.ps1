# 构建前的清场：杀掉锁住 bin/obj 的进程。
# 构建报 MSB3027/MSB3021「文件被某进程锁定」时先跑这个。
# 用法：powershell -NoProfile -File tools/kill-locks.ps1
#
# 【两条路子，各有各的必要】
# 1) 按进程名：App / Api / SmokeTest 的进程名就是它们自己，直说是最可靠的。
#    （注意不能用 GetFileNameWithoutExtension："DayManager.App.exe" 会被剥成 "DayManager"，
#      因为 .App 被当成了扩展名——这个坑实测让脚本整轮失效。）
# 2) 后端可能是 `dotnet F:\...\DayManager.Api.dll` 起来的：进程名是 dotnet
#    （任务管理器里显示 ".NET Host"），跟本仓库没有任何名字关系，只能看命令行。
#    而 dotnet 这个名字太通用，不能按名字杀，必须按"命令行里出现仓库路径"筛。
#
# 【为什么不一上来就按命令行匹配所有进程】
# 编辑器/终端只要打开过本仓库，命令行里就带着仓库路径——实测这样误杀过 VS Code。

$repo = (Split-Path $PSScriptRoot -Parent)
$released = @()

# ---------- ① 按名字（不依赖 WMI，最稳） ----------
foreach ($n in @('DayManager.App', 'DayManager.Api', 'DayManager.SmokeTest')) {
    foreach ($p in (Get-Process -Name $n -ErrorAction SilentlyContinue)) {
        try {
            $released += "$($p.ProcessName)#$($p.Id)"
            Stop-Process -Id $p.Id -Force -ErrorAction Stop
        } catch { }
    }
}

# ---------- ② 托管后端：按命令行里有没有仓库路径 ----------
try {
    foreach ($proc in (Get-CimInstance Win32_Process -ErrorAction Stop)) {
        $raw = $proc.Name
        if ($null -eq $raw) { continue }

        $name = [string]$raw
        if (-not $name.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) { continue }
        if ($name.IndexOf('dotnet', [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }

        $cmd = $proc.CommandLine
        if ($null -eq $cmd) { continue }
        if ($cmd.IndexOf($repo, [StringComparison]::OrdinalIgnoreCase) -lt 0) { continue }

        try {
            $released += "$name#$($proc.ProcessId)"
            Stop-Process -Id $proc.ProcessId -Force -ErrorAction Stop
        } catch { }
    }
} catch {
    # WMI 偶尔会失败。这时至少已经把按名字的那批杀了，
    # 剩下的如果还锁着，重跑一次或手工按 PID 结束即可。
    Write-Output "warn: 命令行扫描失败：$($_.Exception.Message)"
}

if ($released.Count -gt 0) {
    'released: ' + ($released -join ', ')
} else {
    'released: (nothing to kill)'
}

Start-Sleep -Milliseconds 800
