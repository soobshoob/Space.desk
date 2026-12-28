@echo off
chcp 65001 >nul
rem Обновляет уже установленную Space.desk без переустановки:
rem собирает программу из исходников в папке src и копирует новые файлы в папку установки.
rem Настройки и заметки не затрагиваются: они лежат отдельно, в %LocalAppData%\Space.desk.
setlocal
set "ROOT=%~dp0"
set "SRC=%ROOT%dist"
set "DST=%LocalAppData%\Programs\Space.desk"
if not exist "%DST%\Space.desk.exe" (
  echo Установленная Space.desk не найдена в "%DST%".
  echo Сначала установите её: release\Space.desk-Setup.exe
  pause
  exit /b 1
)
echo Останавливаю Space.desk...
taskkill /im Space.desk.exe /f >nul 2>&1
timeout /t 2 /nobreak >nul
echo Собираю программу, подождите около минуты...
pushd "%ROOT%src"
dotnet build Space.desk.csproj -c Release -p:Platform=x64 -nologo -clp:NoSummary;ErrorsOnly > "%ROOT%build-out.log" 2>&1
set BUILDERR=%errorlevel%
popd
if not "%BUILDERR%"=="0" (
  echo.
  echo Сборка не удалась, установленная программа не изменена. Подробности: build-out.log
  start "" "%DST%\Space.desk.exe" --guard
  pause
  exit /b 1
)
echo Копирую новые файлы в "%DST%"...
robocopy "%SRC%" "%DST%" /E /XF *.pdb /R:3 /W:1 /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 (
  echo Не все файлы удалось скопировать. Закройте программы, которые держат папку, и запустите ещё раз.
  start "" "%DST%\Space.desk.exe" --guard
  pause
  exit /b 1
)
echo OK %date% %time%> "%ROOT%build.status"
echo Запускаю обновлённую Space.desk...
start "" "%DST%\Space.desk.exe" --guard
echo Готово.
timeout /t 3 /nobreak >nul
endlocal
