@echo off
setlocal

if not exist "%~dp0.venv\Scripts\python.exe" (
    echo Python environment not found: "%~dp0.venv\Scripts\python.exe"
    pause
    exit /b 1
)

"%~dp0.venv\Scripts\python.exe" -X utf8 "%~dp0read_fan_label.py" %*
set "fan_label_exit_code=%errorlevel%"
if not "%fan_label_exit_code%"=="0" pause
exit /b %fan_label_exit_code%
