@echo off
setlocal
cd /d "%~dp0"

echo ================================================
echo HandbookOpt - Compilacion Release
echo Vintage Story 1.22.7 / .NET 10
echo ================================================
echo.

dotnet build -c Release -p:VintagestoryDir="C:\Users\telle\AppData\Roaming\Vintagestory"
set "BUILD_EXIT=%ERRORLEVEL%"

echo.
if "%BUILD_EXIT%"=="0" (
    echo Compilacion completada correctamente.
) else (
    echo La compilacion fallo. Revisa los errores anteriores.
)
echo.
pause
exit /b %BUILD_EXIT%
