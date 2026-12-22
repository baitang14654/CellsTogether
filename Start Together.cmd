@echo off
setlocal EnableExtensions DisableDelayedExpansion
cd /d "%~dp0" || goto missing
if not exist "coremod\core\host\startup\DeadCellsModding.exe" goto missing
if not exist "coremod\mods\CellsTogether\CellsTogether.dll" goto missing
if not exist "res.pak" goto missing
if defined DCCM_OverridePath_CORE_LOGS goto launch
rem The two Windows processes must never share DCCM's writable log_latest.log.
set "TOGETHER_RUN_LOGS=%~dp0coremod\logs\TogetherRuns\run-%RANDOM%-%RANDOM%-%RANDOM%"
mkdir "%TOGETHER_RUN_LOGS%" 2>nul
if errorlevel 1 goto badlog
set "DCCM_OverridePath_CORE_LOGS=%TOGETHER_RUN_LOGS%"
:launch
start "" "coremod\core\host\startup\DeadCellsModding.exe"
exit /b %errorlevel%
:badlog
echo Could not create the per-process Cells Together log folder.
pause
exit /b 1
:missing
echo Cells Together not installed. See the installation guide.
pause
exit /b 1
