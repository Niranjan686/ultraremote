@echo off
taskkill /F /IM UltraRemote.Client.exe >nul 2>&1
del /Q "%USERPROFILE%\Desktop\SCANiD Remote Support.lnk" >nul 2>&1
rmdir /S /Q "%APPDATA%\Microsoft\Windows\Start Menu\Programs\SCANiD Remote Support" >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\SCANiDRemoteSupport" /f >nul 2>&1
start "" cmd /c "timeout /t 1 /nobreak >nul & rmdir /S /Q ""%LOCALAPPDATA%\SCANiDRemoteSupport"""
