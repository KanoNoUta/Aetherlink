@echo off
chcp 65001 >nul
rem 后台启动服务端 + agent (不弹控制台窗口). 停止用 stop-local.bat
set "ROOT=%~dp0.."
if not exist "%ROOT%\server\local.env" (
  echo 还没初始化, 先运行一次 scripts\run-server-local.bat
  pause
  exit /b 1
)
if not exist "%ROOT%\dist\agent\Aetherlink.Agent.exe" (
  echo 还没编译, 先运行 scripts\build.bat
  pause
  exit /b 1
)
pushd "%ROOT%\server"
where pythonw >nul 2>nul && (
  start "" pythonw -m aetherlink_server serve --env local.env
) || (
  powershell -NoProfile -Command "Start-Process python -ArgumentList '-m','aetherlink_server','serve','--env','local.env' -WindowStyle Hidden"
)
popd
timeout /t 3 /nobreak >nul
if not exist "%ROOT%\dist\agent\agent.json" (
  pushd "%ROOT%\server"
  python -m aetherlink_server add-agent 本机 --env local.env --out "%ROOT%\dist\agent\agent.json"
  popd
)
start "" "%ROOT%\dist\agent\Aetherlink.Agent.exe"
echo 已在后台启动
echo   网页: http://127.0.0.1:38740
echo   日志: server\data\server.log  和  dist\agent\logs\
timeout /t 3 >nul
