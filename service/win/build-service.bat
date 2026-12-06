@echo off
setlocal
set "DIR=%~dp0"
set "ROOT=%DIR%..\.."
set "SERVICE_NAME=TicTackSv"
set "DESC=TicTack real-time one-way file sync. Mirrors active user folders to a backup drive."
set "MODE=auto"
set "USE_PF=0"

:parse_args
if "%~1"=="" goto :args_done
if /i "%~1"=="--aot" (set "MODE=aot" & shift & goto :parse_args)
if /i "%~1"=="--jit" (set "MODE=jit" & shift & goto :parse_args)
if /i "%~1"=="--program-files" (set "USE_PF=1" & shift & goto :parse_args)
goto :usage

:args_done
set "INSTALL_DIR=%DIR%"
if "%USE_PF%"=="1" set "INSTALL_DIR=%ProgramFiles%\TicTack\"
set "EXE=%INSTALL_DIR%TicTackSv.exe"
set "CFG=%DIR%config.yaml"
set "EXAMPLE=%ROOT%\service\win\config_win.yaml.example"

if "%MODE%"=="aot" goto :aot
if "%MODE%"=="jit" goto :jit

echo Publishing framework-dependent (needs the .NET 10 runtime on this machine)...
dotnet publish "%ROOT%\src\TicTack.csproj" -c Release -o "%DIR%."
if errorlevel 1 (pause & exit /b 1)
goto :done

:jit
echo Publishing JIT single-file (runtime bundled, compiles at startup)...
dotnet publish "%ROOT%\src\TicTack.csproj" -c Release -r win-x64 --self-contained /p:PublishSingleFile=true -o "%DIR%."
if errorlevel 1 (pause & exit /b 1)
goto :done

:aot
:: Drop stale JIT sidecars so the dir holds exactly the AOT exe + config.
del /q "%DIR%*.dll" "%DIR%*.runtimeconfig.json" "%DIR%*.deps.json" "%DIR%*.pdb" 2>nul

echo Publishing NativeAOT (needs VS Build Tools with MSVC on this machine)...
dotnet publish "%ROOT%\src\TicTack.csproj" -p:PublishProfile=Aot -o "%DIR%."
if errorlevel 1 (pause & exit /b 1)
goto :done

:usage
echo Usage: %~nx0 [--jit ^| --aot] [--program-files]
echo   (no args)         framework-dependent, needs the .NET 10 runtime
echo   --jit             single exe with the runtime bundled (compiles at startup)
echo   --aot             NativeAOT single exe, instant start (needs VS Build Tools with MSVC)
echo   --program-files   deploy to %%ProgramFiles%%\TicTack instead of service\win\
echo Builds TicTackSv.exe then installs/starts the %SERVICE_NAME% service.
pause
exit /b 1

:done
if not exist "%DIR%TicTackSv.exe" (
    echo ERROR: Publish did not produce %DIR%TicTackSv.exe
    pause
    exit /b 1
)

if not exist "%CFG%" (
    copy "%EXAMPLE%" "%CFG%" >nul
    echo Created %CFG% from the example - edit it for this machine, then run %~nx0 again.
    pause
    exit /b 1
)

:: Install the service (always). Flat gotos: no labels inside () blocks.
sc query "%SERVICE_NAME%" >nul 2>&1
if errorlevel 1 goto :stage
echo Stopping/removing existing %SERVICE_NAME% service...
sc stop "%SERVICE_NAME%" >nul 2>&1

for /L %%i in (1,1,20) do (
    sc query "%SERVICE_NAME%" | find /i "STOPPED" >nul 2>&1
    if not errorlevel 1 goto :service_stopped
    timeout /t 1 /nobreak >nul 2>&1
)

echo ERROR: Service %SERVICE_NAME% did not stop. Aborting install.
pause
exit /b 1

:service_stopped
sc delete "%SERVICE_NAME%" >nul 2>&1

:stage
if "%USE_PF%"=="0" goto :lock_acls
if not exist "%INSTALL_DIR%" mkdir "%INSTALL_DIR%"
copy /y "%DIR%TicTackSv.exe" "%INSTALL_DIR%" >nul
if exist "%DIR%e_sqlite3.dll" copy /y "%DIR%e_sqlite3.dll" "%INSTALL_DIR%" >nul
if exist "%DIR%on-failure.cmd" copy /y "%DIR%on-failure.cmd" "%INSTALL_DIR%" >nul
if not exist "%INSTALL_DIR%config.yaml" copy "%CFG%" "%INSTALL_DIR%config.yaml" >nul

:lock_acls
:: Lock service directory ACLs to SYSTEM + Administrators only (locale-safe SIDs).
icacls "%INSTALL_DIR%." /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" >nul
if errorlevel 1 (echo WARNING: icacls lock failed & pause)

echo Installing %SERVICE_NAME% service...
sc create "%SERVICE_NAME%" binPath= "\"%EXE%\"" start= auto error= normal
if errorlevel 1 (
    echo ERROR: Failed to create %SERVICE_NAME% service.
    pause
    exit /b 1
)

sc description "%SERVICE_NAME%" "%DESC%"
sc sidtype "%SERVICE_NAME%" unrestricted
if errorlevel 1 (echo WARNING: sidtype failed & pause)
sc privs "%SERVICE_NAME%" SeBackupPrivilege/SeRestorePrivilege/SeChangeNotifyPrivilege/SeManageVolumePrivilege
if errorlevel 1 (echo WARNING: privs failed & pause)
sc failureflag "%SERVICE_NAME%" 1
if errorlevel 1 (echo WARNING: failureflag failed & pause)
reg add "HKLM\SYSTEM\CurrentControlSet\Services\%SERVICE_NAME%" /v PreshutdownTimeout /t REG_DWORD /d 180000 /f
if errorlevel 1 (echo WARNING: PreshutdownTimeout failed & pause)
sc sdset "%SERVICE_NAME%" "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)"
if errorlevel 1 (echo WARNING: sdset failed & pause)
sc failure "%SERVICE_NAME%" reset= 86400 actions= restart/60000/restart/60000/restart/60000 command= "\"%INSTALL_DIR%on-failure.cmd\""
if errorlevel 1 (echo WARNING: failure command failed & pause)
reg add "HKLM\SYSTEM\CurrentControlSet\Services\%SERVICE_NAME%" /v ServicesPipeTimeout /t REG_DWORD /d 120000 /f
if errorlevel 1 (echo WARNING: ServicesPipeTimeout failed & pause)

echo Starting %SERVICE_NAME% service...
sc start "%SERVICE_NAME%"

echo.
sc query "%SERVICE_NAME%"
echo.
pause
