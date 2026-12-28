@echo off
chcp 65001 >nul
title Space.desk: цикл сборки (закройте это окно, чтобы остановить)
cd /d "%~dp0"
if exist start-loop.flag del start-loop.flag
echo Цикл сборки Space.desk.
echo Когда в папке появляется файл build.go, проект пересобирается и запускается заново.
echo Закройте это окно, чтобы остановить цикл.
:loop
if exist build.go call :build
timeout /t 2 /nobreak >nul
goto loop

:build
del build.go
echo [%time%] Сборка...
taskkill /im Space.desk.exe /f >nul 2>&1
if exist src\GlassShell.csproj del src\GlassShell.csproj
if exist rename-project.ps1 del rename-project.ps1
if exist rename.status del rename.status
timeout /t 1 /nobreak >nul
pushd src
set BUILDOK=0
dotnet build Space.desk.csproj -c Release -p:Platform=x64 -nologo -clp:NoSummary;ErrorsOnly > "..\build-out.log" 2>&1 && set BUILDOK=1
if "%BUILDOK%"=="0" (
  popd
  echo FAIL %date% %time%> build.status
  echo [%time%] Ошибка сборки, см. build.log
) else (
  popd
  echo OK %date% %time%> build.status
  echo [%time%] Готово, запускаю.
  start "" "dist\Space.desk.exe"
)
exit /b
