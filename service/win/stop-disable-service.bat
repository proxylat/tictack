@echo off
"%SystemRoot%\System32\sc.exe" stop TicTackSv
for /l %%i in (1,1,30) do (
    "%SystemRoot%\System32\sc.exe" query TicTackSv | "%SystemRoot%\System32\find.exe" "STOPPED" >nul && goto :stopped
    "%SystemRoot%\System32\timeout.exe" /t 1 /nobreak >nul
)
echo ERROR: TicTackSv did not stop in time; refusing to force-kill it.
exit /b 1
:stopped
"%SystemRoot%\System32\sc.exe" config TicTackSv start=disabled >nul 2>&1
exit
