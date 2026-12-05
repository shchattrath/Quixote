[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$appProject = Join-Path $repoRoot "Quixote\src\Quixote.App\Quixote.App.csproj"
$artifactRoot = Join-Path $repoRoot "artifacts\packaging-guards"
$bridgeOutput = Join-Path $artifactRoot "bridge"
$appOutput = Join-Path $artifactRoot "app"
$validWeb = Join-Path $artifactRoot "web"
$missingWeb = Join-Path $artifactRoot "missing-web"

function Invoke-External {
  param([string[]]$Arguments)

  $output = & dotnet $Arguments 2>&1
  $exitCode = $LASTEXITCODE
  [pscustomobject]@{
    ExitCode = $exitCode
    Output = ($output | Out-String)
  }
}

if (Test-Path $artifactRoot) {
  Remove-Item $artifactRoot -Recurse -Force
}

try {
  New-Item $bridgeOutput -ItemType Directory -Force | Out-Null
  New-Item $appOutput -ItemType Directory -Force | Out-Null
  New-Item $validWeb -ItemType Directory -Force | Out-Null
  Set-Content (Join-Path $validWeb "index.html") "<!doctype html>"

  $bridgeResult = Invoke-External @(
    "msbuild"
    $appProject
    "/restore"
    "/t:CopyMcpBridge"
    "/p:Configuration=Release"
    "/p:Platform=x64"
    "/p:RuntimeIdentifier=win-x64"
    "/p:McpBridgeOutputPath=$bridgeOutput"
    "/p:OutDir=$appOutput"
    "/v:minimal"
  )
  if ($bridgeResult.ExitCode -ne 0) {
    throw "Bridge packaging target failed:`n$($bridgeResult.Output)"
  }

  $bridgeExe = Join-Path $appOutput "GroupChAIt.McpBridge.exe"
  if (!(Test-Path $bridgeExe)) {
    throw "GroupChAIt.McpBridge.exe was not copied to the app output."
  }

  $bridgeAssembly = [System.Reflection.AssemblyName]::GetAssemblyName(
    (Join-Path $bridgeOutput "GroupChAIt.McpBridge.dll"))
  if ($bridgeAssembly.ProcessorArchitecture -ne [System.Reflection.ProcessorArchitecture]::MSIL) {
    throw "The bridge was not built as AnyCPU: $($bridgeAssembly.ProcessorArchitecture)."
  }

  $deps = Get-Content (Join-Path $bridgeOutput "GroupChAIt.McpBridge.deps.json") -Raw | ConvertFrom-Json
  if ($deps.runtimeTarget.name -like "*win-x64*") {
    throw "The bridge inherited the WinUI win-x64 runtime identifier."
  }

  $guardFailure = Invoke-External @(
    "msbuild"
    $appProject
    "/t:CopyWebUi"
    "/p:WebUiDistPath=$missingWeb"
    "/p:OutDir=$appOutput"
    "/v:minimal"
  )
  if ($guardFailure.ExitCode -eq 0 -or $guardFailure.Output -notmatch "Quixote.Web/dist/index.html is missing") {
    throw "Missing Web UI assets did not fail with the expected guard message.`n$($guardFailure.Output)"
  }

  $guardSuccess = Invoke-External @(
    "msbuild"
    $appProject
    "/t:CopyWebUi"
    "/p:WebUiDistPath=$validWeb"
    "/p:OutDir=$appOutput"
    "/v:minimal"
  )
  if ($guardSuccess.ExitCode -ne 0) {
    throw "Existing Web UI assets failed the guard.`n$($guardSuccess.Output)"
  }
  if (!(Test-Path (Join-Path $appOutput "wwwroot\index.html"))) {
    throw "The existing Web UI assets were not copied."
  }

  Write-Output "Desktop packaging guards passed."
}
finally {
  Remove-Item $artifactRoot -Recurse -Force -ErrorAction SilentlyContinue
}
