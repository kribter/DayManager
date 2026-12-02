# 构建前的清场：杀掉锁住 bin/obj 的进程。
# 构建报 MSB3027/MSB3021「文件被某进程锁定」时先跑这个。
# 用法：powershell -NoProfile -File tools/kill-locks.ps1
Get-Process DayManager.App,DayManager.Api -ErrorAction SilentlyContinue | Stop-Process -Force

# 后端以 "dotnet run" 或 apphost 形式跑时进程名不是 DayManager.Api，
# 只能靠命令行认出来。
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='DayManager.Api.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like '*DayManager.Api*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

Start-Sleep -Milliseconds 800
'released'
