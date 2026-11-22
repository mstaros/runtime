@echo off
setlocal EnableExtensions DisableDelayedExpansion
for %%I in ("%~dp0..\..\..") do set "CheckpointRoot=%%~fI"
if not "%~1"=="" set "DOTNET_INSTALL_DIR=%~f1\.dotnet"
if not defined DOTNET_INSTALL_DIR set "DOTNET_INSTALL_DIR=%CheckpointRoot%\.dotnet"
set "DOTNET_ROOT=%DOTNET_INSTALL_DIR%"

set "CheckpointSubset=clr.runtime+clr.corelib"
if /i "%~2"=="clr.native+clr.corelib" set "CheckpointSubset=clr.native+clr.corelib"
if not "%~2"=="" if /i not "%~2"=="%CheckpointSubset%" goto :usage
if not "%~3"=="" goto :usage

rem vcvarsall reads this setting when the repository initializes its Windows toolchain.
if not defined VCVARS_USER_VERSION set "VCVARS_USER_VERSION=14.44"
if /i not "%VCVARS_USER_VERSION%"=="Preview" (
  for /f "delims=0123456789." %%I in ("%VCVARS_USER_VERSION%") do (
    echo Expected a numeric VCVARS_USER_VERSION or Preview. 1>&2
    exit /b 2
  )
)
set "SkipVCEnvInit="

rem MSVC writes native PDB paths longer than MAX_PATH in a full Guarded worktree.
set "CheckpointDrive="
for %%D in (R Q V W X Y Z S T U P O N M L K J I H G F E D) do if not defined CheckpointDrive if not exist %%D:\ (
  "%SystemRoot%\System32\subst.exe" %%D: "%CheckpointRoot%" >nul 2>nul
  if not errorlevel 1 set "CheckpointDrive=%%D:"
)
if not defined CheckpointDrive (
  echo Unable to map a temporary drive to "%CheckpointRoot%". 1>&2
  exit /b 1
)
call :build
set "CheckpointExit=%errorlevel%"
"%SystemRoot%\System32\subst.exe" %CheckpointDrive% /d
if errorlevel 1 if "%CheckpointExit%"=="0" exit /b 1
exit /b %CheckpointExit%

:build
pushd "%CheckpointDrive%\"
if errorlevel 1 exit /b 1
set "CheckpointSubdir=checkpoint-%VCVARS_USER_VERSION%-%CheckpointDrive:~0,1%"
echo Checkpoint build using MSVC %VCVARS_USER_VERSION%, %CheckpointDrive% and %CheckpointSubset%
call build.cmd -subset %CheckpointSubset% -c Release -rc Release -lc Release "/p:BuildSubdirectory=%CheckpointSubdir%" /p:CMakeArgs=--fresh
if errorlevel 1 goto :done

rem The proof launchers consume these files from the standard Release output.
set "CheckpointBin=artifacts\bin\coreclr\windows.x64.Release"
for %%F in (coreclr.dll clrjit.dll corerun.exe) do (
  copy /y "%CheckpointBin%\%CheckpointSubdir%\%%F" "%CheckpointBin%\%%F" >nul
  if errorlevel 1 goto :done
)
:done
set "BuildExit=%errorlevel%"
popd
exit /b %BuildExit%

:usage
echo Usage: build-runtime.cmd [existing-runtime-repo] [clr.runtime+clr.corelib ^| clr.native+clr.corelib] 1>&2
exit /b 2
