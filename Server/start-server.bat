@echo off
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
set "SAILWIND_SERVER_WRAPPER=1"

if not exist "%~dp0server.config.json" (
    if exist "%~dp0server.config.example.json" (
        copy /y "%~dp0server.config.example.json" "%~dp0server.config.json" >nul
        echo [SailwindCoop.Server] Created default server.config.json next to start-server.bat.
    )
)

set "HAS_CONFIG_OR_WORLD="
for %%A in (%*) do (
    if /i "%%~A"=="--config" set "HAS_CONFIG_OR_WORLD=1"
    if /i "%%~A"=="--world" set "HAS_CONFIG_OR_WORLD=1"
)

if exist "%~dp0SailwindCoop.Server.exe" (
    "%~dp0SailwindCoop.Server.exe" %*
    set "EXIT_CODE=!ERRORLEVEL!"
    goto :finish
)

if exist "%~dp0SailwindCoop.Server.dll" (
    call :check_dotnet
    if errorlevel 1 (
        set "EXIT_CODE=1"
        goto :finish
    )
    dotnet "%~dp0SailwindCoop.Server.dll" %*
    set "EXIT_CODE=!ERRORLEVEL!"
    goto :finish
)

if defined HAS_CONFIG_OR_WORLD (
    set "DEV_CFG_ARGS="
) else (
    set "DEV_CFG_ARGS=--config "%~dp0server.config.json""
)

if exist "%~dp0bin\Release\net8.0\SailwindCoop.Server.exe" (
    "%~dp0bin\Release\net8.0\SailwindCoop.Server.exe" %DEV_CFG_ARGS% %*
    set "EXIT_CODE=!ERRORLEVEL!"
    goto :finish
)

if exist "%~dp0bin\Debug\net8.0\SailwindCoop.Server.exe" (
    "%~dp0bin\Debug\net8.0\SailwindCoop.Server.exe" %DEV_CFG_ARGS% %*
    set "EXIT_CODE=!ERRORLEVEL!"
    goto :finish
)

if exist "%~dp0SailwindCoop.Server.csproj" (
    call :check_dotnet
    if errorlevel 1 (
        set "EXIT_CODE=1"
        goto :finish
    )
    echo [SailwindCoop.Server] Building Server project...
    dotnet build "%~dp0SailwindCoop.Server.csproj" -c Release --nologo
    if errorlevel 1 (
        set "EXIT_CODE=!ERRORLEVEL!"
        goto :finish
    )
    if exist "%~dp0bin\Release\net8.0\SailwindCoop.Server.exe" (
        "%~dp0bin\Release\net8.0\SailwindCoop.Server.exe" %DEV_CFG_ARGS% %*
        set "EXIT_CODE=!ERRORLEVEL!"
        goto :finish
    )
    if exist "%~dp0bin\Release\net8.0\SailwindCoop.Server.dll" (
        dotnet "%~dp0bin\Release\net8.0\SailwindCoop.Server.dll" %DEV_CFG_ARGS% %*
        set "EXIT_CODE=!ERRORLEVEL!"
        goto :finish
    )
)

echo [SailwindCoop.Server] Neither SailwindCoop.Server.exe nor SailwindCoop.Server.dll was found in "%~dp0".
set "EXIT_CODE=1"

:finish
if not "%EXIT_CODE%"=="0" (
    set "SKIP_PAUSE="
    for %%A in (%*) do (
        if /i "%%~A"=="--smoke-boot" set "SKIP_PAUSE=1"
        if /i "%%~A"=="--no-pause" set "SKIP_PAUSE=1"
    )
    if not defined SKIP_PAUSE (
        set "CMDLINE=!CMDCMDLINE!"
        if defined CMDLINE (
            if /i not "!CMDLINE:/c=!"=="!CMDLINE!" (
                echo.
                pause
            )
        )
    )
)
exit /b %EXIT_CODE%

:check_dotnet
where dotnet >nul 2>&1
if errorlevel 1 (
    echo [SailwindCoop.Server] .NET 8 runtime ^(dotnet^) not found in PATH.
    echo Install the .NET 8 Runtime or use a self-contained server package.
    exit /b 1
)
exit /b 0
