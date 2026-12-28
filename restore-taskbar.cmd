@echo off
rem Возвращает панель задач Windows, если оболочка закрылась некорректно.
start "" "%~dp0dist\Space.desk.exe" --restore
