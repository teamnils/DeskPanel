@echo off
rem Installs or updates the agent from dist\agent, including the phone app. Asks for admin rights once.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0agent\scripts\update.ps1"
pause
