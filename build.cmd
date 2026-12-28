@echo off
chcp 65001 >nul
cd /d "%~dp0src"
echo Сборка Space.desk, подождите...
dotnet build Space.desk.csproj -c Release -p:Platform=x64 > "%~dp0build.log" 2>&1
if errorlevel 1 (
  echo.
  echo Сборка не удалась. Подробности в файле build.log рядом с этим файлом.
) else (
  echo.
  echo Готово. Запуск: run.cmd
)
pause
