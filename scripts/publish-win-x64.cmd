@echo off
setlocal

set "PROJECT_ROOT=%~dp0.."
set "PROJECT=%PROJECT_ROOT%\src\KsefMonitor\KsefMonitor.csproj"
set "OUTPUT=%PROJECT_ROOT%\artifacts\win-x64"
set "EXE=%OUTPUT%\KSeFMonitor.exe"

rem Usuwamy tylko stary EXE, aby po nieudanej publikacji nie zostal plik z poprzedniej wersji.
if exist "%EXE%" del /f /q "%EXE%"
if exist "%EXE%" (
  echo Nie mozna usunac starego pliku "%EXE%". Zamknij KSeF Monitor i sprobuj ponownie.
  exit /b 1
)

dotnet publish "%PROJECT%" ^
  --configuration Release ^
  --runtime win-x64 ^
  --self-contained true ^
  --output "%OUTPUT%" ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:PublishTrimmed=false

rem "if errorlevel 1" pomija ujemne kody wyjscia, dlatego porownujemy dokladnie z zerem.
set "PUBLISH_EXIT=%ERRORLEVEL%"
if not "%PUBLISH_EXIT%"=="0" (
  echo.
  echo Publikacja nie powiodla sie ^(kod %PUBLISH_EXIT%^).
  exit /b 1
)

if not exist "%EXE%" (
  echo.
  echo Publikacja zakonczyla sie bez pliku "%EXE%".
  exit /b 1
)

echo.
echo Gotowe: "%EXE%"
endlocal
exit /b 0
