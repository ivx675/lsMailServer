@echo off
TITLE Install lsMailServer Windows Service
echo Installing lsMailServer service...

:: %~dp0 automatically resolves to the folder containing this batch script
sc create lsMailServer binPath= "%~dp0lsMailServer.exe" start= auto DisplayName= "lsMailServer"
sc start lsMailServer

echo.
echo Service installed and started successfully!
pause