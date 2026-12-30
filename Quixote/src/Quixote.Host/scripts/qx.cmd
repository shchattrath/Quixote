@echo off
setlocal enabledelayedexpansion
if not "%~1"=="win" (
  echo Usage: qx win ^<html^|publish^|export^|data^|create^|patch^|close^|list^|get^> 1>&2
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
if "%SUB%"=="publish" goto sub_publish
if "%SUB%"=="export" goto sub_export
if "%SUB%"=="data" goto sub_data
if "%SUB%"=="create" (
  if "%~2"=="--json" (
    echo %~3| curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" --data-binary @- "%BASE%"
    exit /b !errorlevel!
  )
  curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" --data-binary @- "%BASE%"
  exit /b !errorlevel!
)
if "%SUB%"=="patch" (
  if "%~3"=="--json" (
    echo %~4| curl --fail-with-body -sS -X PATCH -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" --data-binary @- "%BASE%/%~2"
    exit /b !errorlevel!
  )
  curl --fail-with-body -sS -X PATCH -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" --data-binary @- "%BASE%/%~2"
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
set "WIN_BUMP="
:html_loop
if "%~1"=="" goto html_run
if "%~1"=="--id" (set "WIN_ID=%~2" & shift & shift & goto html_loop)
if "%~1"=="--title" (set "WIN_TITLE=%~2" & shift & shift & goto html_loop)
if "%~1"=="--file" (set "WIN_FILE=%~2" & shift & shift & goto html_loop)
if "%~1"=="--height" (set "WIN_HEIGHT=%~2" & shift & shift & goto html_loop)
if "%~1"=="--placement" (set "WIN_PLACEMENT=%~2" & shift & shift & goto html_loop)
if "%~1"=="--status" (set "WIN_STATUS=%~2" & shift & shift & goto html_loop)
if "%~1"=="--bump" (set "WIN_BUMP=true" & shift & goto html_loop)
if "%~1"=="--stdin" (set "WIN_FILE=-" & shift & goto html_loop)
echo Unknown option for html: %~1 1>&2
exit /b 2
:html_run
set "DATA_ARG=@-"
if not "!WIN_FILE!"=="" if not "!WIN_FILE!"=="-" set "DATA_ARG=@!WIN_FILE!"
curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: text/html; charset=utf-8" -H "X-Quixote-Id: !WIN_ID!" -H "X-Quixote-Title: !WIN_TITLE!" -H "X-Quixote-Height: !WIN_HEIGHT!" -H "X-Quixote-Placement: !WIN_PLACEMENT!" -H "X-Quixote-Status: !WIN_STATUS!" -H "X-Quixote-Bump: !WIN_BUMP!" --data-binary "!DATA_ARG!" "%BASE%"
exit /b !errorlevel!

:sub_data
shift
set "WIN_ID=%~1"
shift
set "WIN_JSON="
set "WIN_BUMP="
:data_loop
if "%~1"=="" goto data_run
if "%~1"=="--json" (set "WIN_JSON=%~2" & shift & shift & goto data_loop)
if "%~1"=="--bump" (set "WIN_BUMP=true" & shift & goto data_loop)
echo Unknown option for data: %~1 1>&2
exit /b 2
:data_run
if "!WIN_JSON!"=="" (
  echo Provide JSON via --json '{"key":"value"}'. 1>&2
  exit /b 2
)
echo {"payload":{"data":!WIN_JSON!}}| curl --fail-with-body -sS -X PATCH -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" -H "X-Quixote-Bump: !WIN_BUMP!" --data-binary @- "%BASE%/!WIN_ID!"
exit /b !errorlevel!

:sub_publish
shift
set "WIN_ID=%~1"
shift
set "WIN_DIR="
set "WIN_TITLE="
set "WIN_HEIGHT="
set "WIN_PLACEMENT="
set "WIN_BUMP="
:publish_loop
if "%~1"=="" goto publish_run
if "%~1"=="--dir" (set "WIN_DIR=%~f2" & shift & shift & goto publish_loop)
if "%~1"=="--title" (set "WIN_TITLE=%~2" & shift & shift & goto publish_loop)
if "%~1"=="--height" (set "WIN_HEIGHT=%~2" & shift & shift & goto publish_loop)
if "%~1"=="--placement" (set "WIN_PLACEMENT=%~2" & shift & shift & goto publish_loop)
if "%~1"=="--bump" (set "WIN_BUMP=true" & shift & goto publish_loop)
echo Unknown option for publish: %~1 1>&2
exit /b 2
:publish_run
if "!WIN_DIR!"=="" (echo --dir is required 1>&2 & exit /b 2)
set "ESC_DIR=!WIN_DIR:\=\\!"
set "PAYLOAD={\"dir\":\"!ESC_DIR!\""
if not "!WIN_TITLE!"=="" set "PAYLOAD=!PAYLOAD!,\"title\":\"!WIN_TITLE!\""
if not "!WIN_HEIGHT!"=="" set "PAYLOAD=!PAYLOAD!,\"height\":!WIN_HEIGHT!"
if not "!WIN_PLACEMENT!"=="" set "PAYLOAD=!PAYLOAD!,\"placement\":\"!WIN_PLACEMENT!\""
if not "!WIN_BUMP!"=="" set "PAYLOAD=!PAYLOAD!,\"bump\":true"
set "PAYLOAD=!PAYLOAD!}"
echo !PAYLOAD!| curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" --data-binary @- "%BASE%/!WIN_ID!/publish"
exit /b !errorlevel!

:sub_export
shift
set "WIN_ID=%~1"
shift
set "WIN_DIR="
:export_loop
if "%~1"=="" goto export_run
if "%~1"=="--dir" (set "WIN_DIR=%~f2" & shift & shift & goto export_loop)
echo Unknown option for export: %~1 1>&2
exit /b 2
:export_run
if "!WIN_DIR!"=="" (echo --dir is required 1>&2 & exit /b 2)
set "ESC_DIR=!WIN_DIR:\=\\!"
echo {"dir":"!ESC_DIR!"}| curl --fail-with-body -sS -X POST -H "Authorization: Bearer %QUIXOTE_SESSION_TOKEN%" -H "X-Quixote-Thread: %QUIXOTE_THREAD_ID%" -H "Content-Type: application/json" --data-binary @- "%BASE%/!WIN_ID!/export"
exit /b !errorlevel!
