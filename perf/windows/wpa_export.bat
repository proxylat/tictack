@echo off
rem Export ETL trace(s) to pre-filtered CSVs with the TicTack WPA profile.
rem Usage: run_export.bat [profile.wpaProfile] trace.etl [trace2.etl ...]  (or drag-drop files onto it)
rem Output: <etlname>_csv\ folder next to each ETL, with <etlname>_<table>.csv files inside.
setlocal
if "%~1"=="" echo Usage: %~nx0 trace.etl [trace2.etl ...] & exit /b 1

rem Find wpaexporter.exe: 64-bit WPT path first (PATH may resolve to a broken x86 copy),
rem then PATH, then the x86 path as a last resort.
set "WPAEXPORTER=%ProgramFiles%\Windows Kits\10\Windows Performance Toolkit\wpaexporter.exe"
if not exist "%WPAEXPORTER%" (
  where wpaexporter.exe >nul 2>nul
  if errorlevel 1 (
    set "WPAEXPORTER=%ProgramFiles(x86)%\Windows Kits\10\Windows Performance Toolkit\wpaexporter.exe"
    if not exist "%WPAEXPORTER%" (
      echo [ERROR] wpaexporter.exe not found. Install the Windows Performance Toolkit. 1>&2
      exit /b 1
    )
  ) else (
    set "WPAEXPORTER=wpaexporter.exe"
  )
)
echo [WPA] %WPAEXPORTER%

rem Profile: optional explicit .wpaProfile as first arg, else first match next to this batch.
set "PROFILE="
if /i "%~x1"==".wpaProfile" (
  set "PROFILE=%~f1"
  shift
)
if not defined PROFILE for %%P in ("%~dp0*.wpaProfile") do if not defined PROFILE set "PROFILE=%%P"
if not defined PROFILE echo [ERROR] no .wpaProfile found next to %~nx0 1>&2 & exit /b 1
if not exist "%PROFILE%" echo [ERROR] profile not found: %PROFILE% 1>&2 & exit /b 1
echo [PROFILE] %PROFILE%

:next
if "%~1"=="" goto done
echo [%~nx1] exporting...
if not exist "%~dpn1_csv" mkdir "%~dpn1_csv"
"%WPAEXPORTER%" -i "%~1" -symbols -profile "%PROFILE%" -outputfolder "%~dpn1_csv" -prefix "%~n1_"
if errorlevel 1 (
  echo [ERROR] export failed for %~1 1>&2
) else (
  echo [%~nx1] done.
)
shift
goto next
:done
