@echo off
:: add-tool-env.bat <name-or-path> — delegates directly to PowerShell to avoid cmd.exe injection.
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -File "%~dp0add-tool-env.ps1" -- %*
exit /b %errorlevel%
