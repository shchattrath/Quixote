@echo off
setlocal enabledelayedexpansion
if not "%~1"=="win" (
  echo Usage: qx win ^<html^|data^|create^|patch^|close^|list^|get^> 1>&2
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
if "%SUB%"=="html" goto sub_html
if "%SUB%"=="data" goto sub_data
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

:sub_html
shift
set "WIN_ID="
set "WIN_TITLE="
set "WIN_FILE="
set "WIN_HEIGHT="
set "WIN_PLACEMENT="
set "WIN_STATUS="
:html_loop
if "%~1"=="" goto html_run
if "%~1"=="--id" (set "WIN_ID=%~2" & shift & shift & goto html_loop)
if "%~1"=="--title" (set "WIN_TITLE=%~2" & shift & shift & goto html_loop)
if "%~1"=="--file" (set "WIN_FILE=%~2" & shift & shift & goto html_loop)
if "%~1"=="--height" (set "WIN_HEIGHT=%~2" & shift & shift & goto html_loop)
if "%~1"=="--placement" (set "WIN_PLACEMENT=%~2" & shift & shift & goto html_loop)
if "%~1"=="--status" (set "WIN_STATUS=%~2" & shift & shift & goto html_loop)
if "%~1"=="--stdin" (set "WIN_FILE=-" & shift & goto html_loop)
echo Unknown option for html: %~1 1>&2
exit /b 2
:html_run
set "DATA_ARG=@-"
if not "!WIN_FILE!"=="" if not "!WIN_FILE!"=="-" set "DATA_ARG=@!WIN_FILE!"
curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "Content-Type: text/html; charset=utf-8" -H "X-Quixote-Id: !WIN_ID!" -H "X-Quixote-Title: !WIN_TITLE!" -H "X-Quixote-Height: !WIN_HEIGHT!" -H "X-Quixote-Placement: !WIN_PLACEMENT!" -H "X-Quixote-Status: !WIN_STATUS!" --data-binary "!DATA_ARG!" "%BASE%"
exit /b !errorlevel!

:sub_data
set "WIN_ID=%~2"
if not "%~3"=="--json" (
  echo Provide JSON via --json '{"key":"value"}'. 1>&2
  exit /b 2
)
set "WIN_JSON=%~4"
echo {"payload":{"data":!WIN_JSON!}}| curl --fail-with-body -sS -X PATCH -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "Content-Type: application/json" --data-binary @- "%BASE%/!WIN_ID!"
exit /b !errorlevel!
