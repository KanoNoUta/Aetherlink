@echo off
chcp 65001 >nul
rem 停止后台运行的 agent 和服务端 (不会关游戏)
taskkill /IM Aetherlink.Agent.exe /F >nul 2>nul && echo 已停止 agent
powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -like '*aetherlink_server*serve*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force; Write-Output ('已停止服务端 PID ' + $_.ProcessId) }"
timeout /t 2 >nul
