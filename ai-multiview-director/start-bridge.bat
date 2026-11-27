@echo off
rem Starts the bridge: finds the headset, serves the dashboard, opens it when the game starts. Leave this window open.
rem (Unity starts the bridge by itself when the project is open, so you only need this without Unity.)
cd /d "%~dp0bridge"
where node >nul 2>nul || (echo Node.js is not installed. Get the LTS version from https://nodejs.org & pause & exit /b 1)
if not exist .env copy .env.example .env >nul
node server.js
pause
