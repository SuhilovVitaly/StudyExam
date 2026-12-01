@echo off
setlocal
cd /d "%~dp0StudyExam"
if not exist "bin\Release\net10.0\StudyExam.dll" (
  dotnet build -c Release
  if errorlevel 1 goto finish
)
echo https://localhost:7443
dotnet "bin\Release\net10.0\StudyExam.dll" --ensure-token Owner
:finish
pause
