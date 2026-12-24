@echo off
cd /d "%~dp0"
set "APP=src\WhisperLive\bin\Release\net9.0-windows10.0.22621.0\WhisperLive.exe"
if not exist "%APP%" dotnet build src\WhisperLive\WhisperLive.csproj -c Release -v quiet
if not exist "%APP%" ( echo Falha ao compilar o app. & pause & exit /b 1 )
docker info >nul 2>&1 || ( echo Iniciando o Docker Desktop... & docker desktop start )
docker compose -f docker\docker-compose.yml --profile gpu up -d
if errorlevel 1 ( echo Abra o Docker Desktop e tente de novo. & pause & exit /b 1 )
echo Aguardando o motor de legendas...
:wait
curl -s -f -m 2 http://127.0.0.1:5000/health >nul 2>&1 && goto ready
timeout /t 2 /nobreak >nul
goto wait
:ready
tasklist /fi "imagename eq WhisperLive.exe" | find /i "WhisperLive.exe" >nul || start "" "%APP%"
