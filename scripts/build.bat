@echo off
chcp 65001 >nul
setlocal
set "ROOT=%~dp0.."
echo [1/2] 编译 Agent ...
dotnet publish "%ROOT%\agent\Aetherlink.Agent\Aetherlink.Agent.csproj" -c Release -r win-x64 --self-contained false -o "%ROOT%\dist\agent" || goto :err
echo [2/2] 编译插件 (引用本机卫月 %%APPDATA%%\XIVLauncherCN\addon\Hooks\dev) ...
dotnet build "%ROOT%\plugin\Aetherlink.Plugin\Aetherlink.Plugin.csproj" -c Release -o "%ROOT%\dist\plugin\Aetherlink" || goto :err
echo.
echo 完成
echo   Agent : %ROOT%\dist\agent\Aetherlink.Agent.exe
echo   插件  : %ROOT%\dist\plugin\Aetherlink\Aetherlink.dll
echo           (卫月 设置 - 实验性 - 开发插件路径, 加这个 dll 的完整路径, 然后在插件列表里启用 Aetherlink)
exit /b 0
:err
echo 编译失败
exit /b 1
