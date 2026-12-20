@echo off
rem ---------------------------------------------------------------------------
rem  DartScape launcher script.
rem
rem    run.cmd             start the game server (bin\)
rem    run.cmd client      start the client directly
rem    run.cmd launcher    start the launcher
rem    run.cmd status      show the status page URL
rem
rem  Run build.cmd first.
rem ---------------------------------------------------------------------------

setlocal
set "BIN=%~dp0bin"

if /i "%~1"=="client" goto :client
if /i "%~1"=="launcher" goto :launcher
if /i "%~1"=="status" goto :status

rem Default: start the game server, passing all arguments through.
if not exist "%BIN%\DartScape.Server.exe" (
  echo bin\DartScape.Server.exe not found.
  echo Run build.cmd first.
  exit /b 1
)
cd /d "%BIN%"
DartScape.Server.exe %*
exit /b %ERRORLEVEL%

:client
set "EXE=DartScape.Client.exe"
shift
goto :run

:launcher
set "EXE=DartScape.Launcher.exe"
shift
goto :run

:run
if not exist "%BIN%\%EXE%" (
  echo bin\%EXE% not found.
  echo Run build.cmd first.
  exit /b 1
)
set "ARGS="
:collect
if "%~1"=="" goto :launch
set ARGS=%ARGS% "%~1"
shift
goto :collect

:launch
cd /d "%BIN%"
%EXE% %ARGS%
exit /b %ERRORLEVEL%

:status
echo   public : http://localhost:43595/
echo   admin  : http://localhost:43596/   ^(LAN only^)
echo   game   : localhost:43594
exit /b 0
