@echo off
rem TicTackSv SCM failure action: snapshot service state for post-mortem.
rem Runs as LocalSystem on crash; caps failure-actions.log at 1 MiB.
setlocal
set "LOG=%~dp0failure-actions.log"
for %%F in ("%LOG%") do if exist "%%~F" if %%~zF GTR 1048576 move /Y "%LOG%" "%LOG%.1" >nul 2>&1
echo [%DATE% %TIME%] TicTackSv failure action fired>> "%LOG%"
"%SystemRoot%\System32\sc.exe" query TicTackSv>> "%LOG%" 2>&1
"%SystemRoot%\System32\tasklist.exe" /FI "IMAGENAME eq TicTackSv.exe" /FO TABLE>> "%LOG%" 2>&1
echo.>> "%LOG%"
