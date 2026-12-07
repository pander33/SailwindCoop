@echo off
setlocal
cd /d "%~dp0"

if exist "%~dp0SailwindCoop.Server.exe" (
    "%~dp0SailwindCoop.Server.exe" %*
    exit /b %ERRORLEVEL%
)

if exist "%~dp0SailwindCoop.Server.dll" (
    where dotnet >nul 2>&1
    if errorlevel 1 (
        echo [SailwindCoop.Server] .NET 8 runtime ^(dotnet^) not found in PATH.
        echo Install the .NET 8 Runtime or use a self-contained server package.
        exit /b 1
    )
    dotnet "%~dp0SailwindCoop.Server.dll" %*
    exit /b %ERRORLEVEL%
)

echo [SailwindCoop.Server] Neither SailwindCoop.Server.exe nor SailwindCoop.Server.dll was found in "%~dp0".
exit /b 1
