@echo off
chcp 65001 >nul
rem 本机测试: 服务端只监听 127.0.0.1:38740, 数据在 server\data
cd /d "%~dp0..\server"
if not exist local.env (
  python -m aetherlink_server init-local --env local.env || goto :err
)
echo 打开 http://127.0.0.1:38740
python -m aetherlink_server serve --env local.env
pause
exit /b 0
:err
pause
exit /b 1
