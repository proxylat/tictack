@echo off
REM Click-to-capture: WPR (your .wprp) + RAMMap (.rmp) + VMMap (.mmp + .csv).
REM Put your .wprp next to this file, double-click, press any key to stop.
setlocal EnableDelayedExpansion

set "WPTDIR="
if exist "%ProgramFiles(x86)%\Windows Kits\10\Windows Performance Toolkit\wpr.exe" set "WPTDIR=%ProgramFiles(x86)%\Windows Kits\10\Windows Performance Toolkit"
if not defined WPTDIR if exist "%ProgramFiles%\Windows Kits\10\Windows Performance Toolkit\wpr.exe" set "WPTDIR=%ProgramFiles%\Windows Kits\10\Windows Performance Toolkit"
if not defined WPTDIR ( echo ERROR: wpr.exe not found. & pause & exit /b 1 )

set "RAMMAP="
for %%F in ("%~dp0RAMMap*.exe") do if not defined RAMMAP set "RAMMAP=%%~fF"
if not defined RAMMAP for %%F in ("%ProgramFiles%\Sysinternals\RAMMap*.exe") do if not defined RAMMAP set "RAMMAP=%%~fF"
if not defined RAMMAP for %%F in ("%ProgramFiles(x86)%\Sysinternals\RAMMap*.exe") do if not defined RAMMAP set "RAMMAP=%%~fF"
if not defined RAMMAP ( echo ERROR: RAMMap.exe not found. & pause & exit /b 1 )

set "VMMAP="
for %%F in ("%~dp0vmmap*.exe") do if not defined VMMAP set "VMMAP=%%~fF"
if not defined VMMAP for %%F in ("%ProgramFiles%\Sysinternals\vmmap*.exe") do if not defined VMMAP set "VMMAP=%%~fF"
if not defined VMMAP for %%F in ("%ProgramFiles(x86)%\Sysinternals\vmmap*.exe") do if not defined VMMAP set "VMMAP=%%~fF"
if not defined VMMAP ( echo ERROR: vmmap.exe not found. & pause & exit /b 1 )

set "WPRP="
set "NWPRP=0"
for %%F in ("%~dp0*.wprp") do ( set "WPRP=%%~fF" & set /a NWPRP+=1 )
if !NWPRP! EQU 0 ( echo ERROR: no .wprp next to %~nx0. & pause & exit /b 1 )
if !NWPRP! NEQ 1 ( echo ERROR: !NWPRP! .wprp files next to %~nx0, keep one. & pause & exit /b 1 )

set "TS=%DATE:~-4%-%DATE:~4,2%-%DATE:~7,2%_%TIME:~0,2%-%TIME:~3,2%"
set "TS=!TS: =0!"
set "OUTDIR=%userprofile%\Desktop\MemCapture_!TS!"
mkdir "!OUTDIR!" >nul 2>&1
set "STEM=!OUTDIR!\Cap_!TS!"

"!WPTDIR!\wpr.exe" -cancel >nul 2>&1
"!WPTDIR!\wpr.exe" -start "!WPRP!" -filemode
echo Recording... press any key to SNAPSHOT and stop.
pause >nul

echo [1/3] RAMMap snapshot...
"!RAMMAP!" "!STEM!.rmp" /accepteula
echo If RAMMap is still open, close it. Then press any key.
pause >nul

echo [2/3] VMMap snapshots...
for %%E in (TicTackSv.exe Corpus.exe) do (
    set "FOUND=0"
    for /f "tokens=2 delims=," %%P in ('tasklist /fi "imagename eq %%E" /fo csv /nh 2^>nul') do (
        set "PID=%%P"
        set "PID=!PID:"=!"
        if "!PID!" NEQ "" if "!PID!" NEQ "No" (
            set "FOUND=1"
            echo   %%E pid !PID! ...
            "!VMMAP!" -p !PID! "!STEM!_%%~nE_!PID!.mmp" /accepteula
            "!VMMAP!" -p !PID! "!STEM!_%%~nE_!PID!.csv" /accepteula
        )
    )
    if "!FOUND!" EQU "0" echo   %%E not running, skipped.
)

echo [3/3] Stopping WPR...
"!WPTDIR!\wpr.exe" -stop "!STEM!.etl" -skipPdbGen -compress

echo Done: !OUTDIR!
pause
