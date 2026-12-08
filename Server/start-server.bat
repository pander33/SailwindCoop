@echo off
setlocal EnableExtensions DisableDelayedExpansion
cd /d "%~dp0"
set "SAILWIND_SERVER_WRAPPER="
set "_CMDLINE_CHECK=%CMDCMDLINE:"=%"
(set _CMDLINE_CHECK) 2>nul | findstr /i /r /c:"^_CMDLINE_CHECK=.* /c" >nul && set "SAILWIND_SERVER_WRAPPER=1"
set "_CMDLINE_CHECK="

set "HAS_CONFIG_OR_WORLD="
set "SKIP_PAUSE="
:scan_args
if not "%~1"=="" goto :check_arg
if [%1]==[] goto :scan_done
:check_arg
if /i "%~1"=="--config" set "HAS_CONFIG_OR_WORLD=1"
if /i "%~1"=="--world" set "HAS_CONFIG_OR_WORLD=1"
if /i "%~1"=="--smoke-boot" set "SKIP_PAUSE=1"
if /i "%~1"=="--no-pause" set "SKIP_PAUSE=1"
shift
goto :scan_args
:scan_done

if exist "%~dp0SailwindCoop.Server.exe" goto :run_pkg_exe
if exist "%~dp0SailwindCoop.Server.dll" goto :run_pkg_dll
if exist "%~dp0bin\Release\net10.0\SailwindCoop.Server.exe" goto :run_dev_rel
if exist "%~dp0bin\Debug\net10.0\SailwindCoop.Server.exe" goto :run_dev_dbg
if exist "%~dp0SailwindCoop.Server.csproj" goto :build_dev

echo [SailwindCoop.Server] Neither SailwindCoop.Server.exe nor SailwindCoop.Server.dll was found in "%~dp0".
call :maybe_pause_wrapper
exit /b 1

:run_pkg_exe
"%~dp0SailwindCoop.Server.exe" %*
exit /b %ERRORLEVEL%

:run_pkg_dll
call :check_dotnet
set "FAIL_RC=%ERRORLEVEL%"
if not "%FAIL_RC%"=="0" goto :fail_with_wrapper_pause
dotnet "%~dp0SailwindCoop.Server.dll" %*
exit /b %ERRORLEVEL%

:run_dev_rel
if defined HAS_CONFIG_OR_WORLD goto :run_dev_rel_direct
"%~dp0bin\Release\net10.0\SailwindCoop.Server.exe" --config "%~dp0server.config.json" %*
exit /b %ERRORLEVEL%
:run_dev_rel_direct
"%~dp0bin\Release\net10.0\SailwindCoop.Server.exe" %*
exit /b %ERRORLEVEL%

:run_dev_dbg
if defined HAS_CONFIG_OR_WORLD goto :run_dev_dbg_direct
"%~dp0bin\Debug\net10.0\SailwindCoop.Server.exe" --config "%~dp0server.config.json" %*
exit /b %ERRORLEVEL%
:run_dev_dbg_direct
"%~dp0bin\Debug\net10.0\SailwindCoop.Server.exe" %*
exit /b %ERRORLEVEL%

:build_dev
call :check_dotnet
set "FAIL_RC=%ERRORLEVEL%"
if not "%FAIL_RC%"=="0" goto :fail_with_wrapper_pause
echo [SailwindCoop.Server] Building Server project...
dotnet build "%~dp0SailwindCoop.Server.csproj" -c Release --nologo
set "FAIL_RC=%ERRORLEVEL%"
if not "%FAIL_RC%"=="0" goto :fail_with_wrapper_pause
if exist "%~dp0bin\Release\net10.0\SailwindCoop.Server.exe" goto :run_dev_rel
if exist "%~dp0bin\Release\net10.0\SailwindCoop.Server.dll" goto :run_dev_dll
echo [SailwindCoop.Server] Build succeeded but server binary was not found.
set "FAIL_RC=1"
goto :fail_with_wrapper_pause

:run_dev_dll
if defined HAS_CONFIG_OR_WORLD goto :run_dev_dll_direct
dotnet "%~dp0bin\Release\net10.0\SailwindCoop.Server.dll" --config "%~dp0server.config.json" %*
exit /b %ERRORLEVEL%
:run_dev_dll_direct
dotnet "%~dp0bin\Release\net10.0\SailwindCoop.Server.dll" %*
exit /b %ERRORLEVEL%

:fail_with_wrapper_pause
if not defined FAIL_RC set "FAIL_RC=1"
call :maybe_pause_wrapper
exit /b %FAIL_RC%

:maybe_pause_wrapper
if not defined SAILWIND_SERVER_WRAPPER exit /b 0
if defined SKIP_PAUSE exit /b 0
if defined CI exit /b 0
if defined GITHUB_ACTIONS exit /b 0
echo.
pause
exit /b 0

:check_dotnet
where dotnet >nul 2>&1
if errorlevel 1 (
    echo [SailwindCoop.Server] .NET 10 runtime ^(dotnet^) not found in PATH.
    echo Install the .NET 10 Runtime or use a self-contained server package.
    exit /b 1
)
exit /b 0
