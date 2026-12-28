@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "ERRORLEVEL="
set "WORKSHOP_VDF=%~dp0upload_en.vdf"
set "PAYLOAD_DIR=%~dp0..\artifacts\current"
if not exist "%PAYLOAD_DIR%\manifest.xml" goto missing_vdf
if not exist "%PAYLOAD_DIR%\YuyuanPerfFix.dll" goto missing_vdf

powershell.exe -NoProfile -NonInteractive -Command "$text = Get-Content -LiteralPath $env:WORKSHOP_VDF -Raw -Encoding UTF8 -ErrorAction Stop; if ($text -notmatch '(?m)^[ \t]*\x22publishedfileid\x22[ \t]+\x223844738571\x22[ \t]*\r?$') { exit 1 }; $expected = ([IO.Path]::GetFullPath($env:PAYLOAD_DIR) -replace '\\', '/'); if ($text -notmatch ('(?m)^[ \t]*\x22contentfolder\x22[ \t]+\x22' + [regex]::Escape($expected) + '\x22[ \t]*\r?$')) { exit 2 }"
if errorlevel 2 goto wrong_payload
if errorlevel 1 goto wrong_item

if not defined STEAMCMD_EXE for %%I in (steamcmd.exe) do set "STEAMCMD_EXE=%%~$PATH:I"
if not defined STEAMCMD_EXE for %%D in (C D E F G H I J K L M N O P Q R S T U V W X Y Z) do if not defined STEAMCMD_EXE if exist "%%D:\STEAMCMD\steamcmd.exe" set "STEAMCMD_EXE=%%D:\STEAMCMD\steamcmd.exe"
if not defined STEAMCMD_EXE goto missing_steamcmd
if not exist "%STEAMCMD_EXE%" goto missing_steamcmd

echo This updates existing Workshop item 3844738571 with the English title and description.
echo upload_zh.bat uses the Chinese VDF instead; run only one of the two.
echo VDF: "%WORKSHOP_VDF%"
choice /c YN /n /m "Has the required review passed and is this VDF approved? [Y/N] "
if not "%errorlevel%"=="1" exit /b 1
set "SteamAccount="
set /p "SteamAccount=Steam account name (not password): "
set SteamAccount | findstr /i /r /x /c:"SteamAccount=[A-Z0-9_][A-Z0-9_]*" >nul
if errorlevel 1 goto invalid_account

"%STEAMCMD_EXE%" +login "%SteamAccount%" +workshop_build_item "%WORKSHOP_VDF%" +quit
set "STEAMCMD_RESULT=%errorlevel%"
echo SteamCMD exit code: %STEAMCMD_RESULT%. Check the output above for the item update result.
pause
exit /b %STEAMCMD_RESULT%

:ambiguous
echo More than one local English VDF and payload pair was found. Nothing was uploaded.
goto failed
:missing_vdf
echo The local VDF or artifacts\current payload is missing. Nothing was uploaded.
goto failed
:wrong_payload
echo The VDF contentfolder does not point to artifacts\current. Nothing was uploaded.
goto failed
:wrong_item
echo The VDF does not name Workshop item 3844738571. Nothing was uploaded.
goto failed
:missing_steamcmd
echo SteamCMD was not found. Set STEAMCMD_EXE to the full path to steamcmd.exe.
goto failed
:invalid_account
echo Enter a Steam account name using letters, digits or underscores, not a password.
:failed
pause
exit /b 1
