@echo off
TITLE Uninstall MailServer Windows Service
echo ========================================
echo Stopping and Uninstalling MailServer...
echo ========================================

:: Stop the service cleanly
sc stop lsMailServer

:: Wait a brief moment for the service to fully release locks
timeout /t 3 /nobreak >nul

:: Delete the service registration
sc delete lsMailServer

echo.
echo ========================================
echo Service uninstalled successfully!
echo ========================================
pause