@echo off
chcp 65001 >nul
set "AGENT_DIR=%~dp0..\dist\agent"
if not exist "%AGENT_DIR%\Aetherlink.Agent.exe" (
  echo 还没编译, 先运行 scripts\build.bat
  pause
  exit /b 1
)
if not exist "%AGENT_DIR%\agent.json" (
  if exist "%~dp0..\server\local.env" (
    rem 本机测试: 直接在本机服务端新建一台叫「本机」的训练机
    pushd "%~dp0..\server"
    python -m aetherlink_server add-agent 本机 --env local.env --out "%AGENT_DIR%\agent.json"
    popd
  )
)
if not exist "%AGENT_DIR%\agent.json" (
  echo 先在网页「训练机」里新建一台, 把弹出的 agent.json 保存到:
  echo   %AGENT_DIR%\agent.json
  pause
  exit /b 1
)
cd /d "%AGENT_DIR%"
".\Aetherlink.Agent.exe" --console
pause
