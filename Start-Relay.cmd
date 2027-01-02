@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "DOTNET_TieredCompilation=0"
for %%I in ("%~dp0..") do set "GAME=%%~fI"
set "PACK=%~dp0Play"
set "PROF=%PACK%\Profile"
set "CORE=%PACK%\coremod"
set "BIN=%CORE%\core\host\startup\DeadCellsModding.exe"
if not exist "%GAME%\deadcells.exe" goto missing
if not exist "%GAME%\res.pak" goto missing
if not exist "%BIN%" goto missing
if not exist "%PACK%\mods\CellsTogether\CellsTogether.dll" goto missing
if not exist "%PACK%\mods\CellsTogether\res.pak" goto missing
cd /d "%GAME%" || goto missing
for %%I in ("%PROF%\save\MSave" "%PROF%\config" "%PROF%\data" "%PROF%\Emotes" "%CORE%\cache") do (
    if not exist "%%~I\" mkdir "%%~I" 2>nul
    if not exist "%%~I\" goto cannotwrite
)
set "DCCM_OverridePath_GAME_ROOT=%GAME%"
set "DCCM_OverridePath_CORE_ROOT=%CORE%"
set "DCCM_OverridePath_CORE_MODS=%PACK%\mods"
set "DCCM_OverridePath_SAVE_ROOT=%PROF%\save"
set "HH2_RELAY_PROFILE=%PROF%\save"
set "DCCM_SAVE_SLOT="
set "TOGETHER_QA="
set "TOGETHER_SCENARIO="
rem Put the lock attempt inside an already redirected block: cmd reports a
rem failed handle redirection to the parent before the command itself runs.
rem cmd holds handle 9 until the game exits. The file may remain on disk -
rem only an open writer owns a slot, so a crashed window can never strand it.
set "RELAY_WINDOW="
set "RELAY_RC=1"
for %%N in (1 2 3 4 5 6 7 8) do (
    if not defined RELAY_WINDOW (
        call :window %%N 9>>"%PROF%\window-%%N.lock"
    ) 2>nul
)
if not defined RELAY_WINDOW goto busy
if not "%RELAY_RC%"=="0" goto failed
exit /b 0

:window
set "RELAY_WINDOW=%~1"
set "RUNLOG=%PACK%\logs\run-%~1-%RANDOM%-%RANDOM%-%RANDOM%"
set "DCCM_OverridePath_CORE_LOGS=%RUNLOG%"
set "WINDOW_ROOT=%PROF%"
set "WINDOW_CACHE=%CORE%\cache"
if not "%~1"=="1" (
    set "WINDOW_ROOT=%PROF%\Windows\%~1"
    set "WINDOW_CACHE=%CORE%\cache\window-%~1"
)
for %%I in ("%WINDOW_ROOT%\config" "%WINDOW_ROOT%\data" "%WINDOW_CACHE%" "%RUNLOG%") do (
    if not exist "%%~I\" mkdir "%%~I" 2>nul
    if not exist "%%~I\" exit /b 1
)
rem New windows inherit preferences once. Identity, rooms and emotes still
rem resolve from HH2_RELAY_PROFILE. DCCM writes its own config on shutdown.
if not "%~1"=="1" (
    for %%F in (modcore.json DeadCellsMultiplayerMod.MultiplayerSettings.json) do (
        if not exist "%WINDOW_ROOT%\config\%%F" if exist "%PROF%\config\%%F" (
            copy /b "%PROF%\config\%%F" "%WINDOW_ROOT%\config\%%F" >nul
        )
    )
)
set "DCCM_OverridePath_CORE_CONFIG=%WINDOW_ROOT%\config"
set "DCCM_OverridePath_CORE_CACHE=%WINDOW_CACHE%"
set "DCCM_OverridePath_CORE_DATA=%WINDOW_ROOT%\data"
echo Cells Together 1.0.37
echo Window %RELAY_WINDOW%
echo Logs  "%RUNLOG%"
"%BIN%" 2>&1
set "RELAY_RC=%ERRORLEVEL%"
exit /b %RELAY_RC%

:busy
echo All eight windows are in use or the profile is not writable.
goto problem
:failed
echo Startup stopped. Please check "%RUNLOG%".
goto problem
:cannotwrite
echo Could not create the local profile under "%PACK%".
goto problem
:missing
echo Extract the entire CellsTogether-1.0.37 folder directly inside Dead Cells first.
:problem
pause
exit /b 1
