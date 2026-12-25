@echo off
setlocal enabledelayedexpansion
if not "%~1"=="win" (
  echo Usage: qx win ^<create^|patch^|close^|list^|get^> 1>&2
  exit /b 2
)
shift
if "%QUIXOTE_HOST_URL%"=="" (echo QUIXOTE_HOST_URL is not set 1>&2 & exit /b 2)
if "%QUIXOTE_SESSION_TOKEN%"=="" (echo QUIXOTE_SESSION_TOKEN is not set 1>&2 & exit /b 2)
set SUB=%~1
set BASE=%QUIXOTE_HOST_URL%/api/windows
if "%SUB%"=="list" (
  curl --fail-with-body -sS -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" "%BASE%"
  exit /b !errorlevel!
)
if "%SUB%"=="get" (
  curl --fail-with-body -sS -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" "%BASE%/%~2"
  exit /b !errorlevel!
)
if "%SUB%"=="close" (
  curl --fail-with-body -sS -X DELETE -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" "%BASE%/%~2"
  exit /b !errorlevel!
)
if "%SUB%"=="create" (
  if "%~2"=="--json" (
    echo %~3| curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "Content-Type: application/json" --data-binary @- "%BASE%"
    exit /b !errorlevel!
  )
  curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "Content-Type: application/json" --data-binary @- "%BASE%"
  exit /b !errorlevel!
)
if "%SUB%"=="patch" (
  if "%~3"=="--json" (
    echo %~4| curl --fail-with-body -sS -X PATCH -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "Content-Type: application/json" --data-binary @- "%BASE%/%~2"
    exit /b !errorlevel!
  )
  curl --fail-with-body -sS -X PATCH -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "Content-Type: application/json" --data-binary @- "%BASE%/%~2"
  exit /b !errorlevel!
)
echo Unknown subcommand: %SUB% 1>&2
exit /b 2
