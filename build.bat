@echo off
cd /d "%~dp0"
echo Zamykanie uruchomionego programu (jesli dziala)...
taskkill /IM Kubuniu-MikroTik-Modem-Manager.exe /F >nul 2>&1
timeout /t 1 /nobreak >nul
if exist "%~dp0publish" rmdir /s /q "%~dp0publish"
if exist "%~dp0bin" rmdir /s /q "%~dp0bin"
if exist "%~dp0obj" rmdir /s /q "%~dp0obj"
echo Kompilacja Kubuniu-MikroTik-Modem-Manager...
dotnet publish MikroTikPanel.csproj -c Release -r win-x64 --self-contained false -p:SelfContained=false -p:PublishSingleFile=true -o "%~dp0publish" > "%~dp0build.log" 2>&1
if errorlevel 1 (
  echo BUILD FAILED>> "%~dp0build.log"
  type "%~dp0build.log"
  echo.
  echo *** BLAD KOMPILACJI - plik .exe NIE zostal zaktualizowany ***
  pause
  exit /b 1
)
echo BUILD OK>> "%~dp0build.log"
type "%~dp0build.log"
echo.
echo Gotowe. Uruchamiam nowa wersje...
start "" "%~dp0publish\Kubuniu-MikroTik-Modem-Manager.exe"
timeout /t 3
