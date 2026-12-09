@echo off
setlocal
cd /d "%~dp0.."
set "UU_USB_HOME=%CD%"
if not exist "%CD%\build\publish\UUUsbRedirector.exe" (
  echo Development build missing. Publish the WPF project first.
  pause
  exit /b 1
)
start "UU USB Redirector" "%CD%\build\publish\UUUsbRedirector.exe"
