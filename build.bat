@echo off
setlocal
cd /d "%~dp0"

dotnet build "src\PicViewer\PicViewer.csproj" -c Release %*
if errorlevel 1 (
    echo Build failed.
    exit /b %errorlevel%
)

echo Build succeeded.
exit /b 0
