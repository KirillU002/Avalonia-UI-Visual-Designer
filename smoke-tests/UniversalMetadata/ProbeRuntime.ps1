#Requires -Version 7.0
param([Parameter(Mandatory=$true)][string]$ProjectPath,[string]$ProbeFile='MetadataRuntimeProbe.cs.txt',[string]$ResultName='generated-runtime.txt',[string]$CaptureDirectory='')
$ErrorActionPreference='Stop'
$root=(Resolve-Path -LiteralPath $ProjectPath).Path
$project=@(Get-ChildItem -LiteralPath $root -File -Filter '*.csproj')
if($project.Count -ne 1){throw 'Expected one generated project'}
$entry=Join-Path $root 'App.axaml.cs';$probe=Join-Path $root 'MetadataRuntimeProbe.cs'
if(Test-Path -LiteralPath $probe){throw 'Fresh generated project required'}
$saved=[IO.File]::ReadAllBytes($entry)
$previousCaptureTimeout = $env:UIA_CAPTURE_TIMEOUT_SECONDS
if($ProbeFile -notmatch '^[A-Za-z0-9.-]+\.cs\.txt$' -or $ResultName -notmatch '^[A-Za-z0-9.-]+\.txt$'){throw 'Invalid probe/result filename'}
$env:METADATA_RUNTIME_RESULT=Join-Path (Split-Path -Parent $root) $ResultName
if(Test-Path -LiteralPath $env:METADATA_RUNTIME_RESULT){Remove-Item -LiteralPath $env:METADATA_RUNTIME_RESULT}
try{
 $source=[Text.Encoding]::UTF8.GetString($saved);$marker='desktop.MainWindow = new MainWindow();'
 if(-not $source.Contains($marker)){throw 'Generated startup marker missing'}
 [IO.File]::WriteAllText($entry,$source.Replace($marker,'{ '+$marker+' global::MetadataRuntimeProbe.Attach(desktop, desktop.MainWindow); }'),[Text.UTF8Encoding]::new($false))
 Copy-Item -LiteralPath (Join-Path $PSScriptRoot $ProbeFile) -Destination $probe
 & dotnet restore $project[0].FullName -v:q;if($LASTEXITCODE -ne 0){throw 'Generated restore failed'}
 & dotnet build $project[0].FullName -c Release --no-restore -m:1 -v:q;if($LASTEXITCODE -ne 0){throw 'Generated build failed'}
 [xml]$xml=Get-Content -LiteralPath $project[0].FullName -Raw
 $dll=Join-Path $root ('bin/Release/'+[string]$xml.Project.PropertyGroup.TargetFramework+'/'+$project[0].BaseName+'.dll')
 $runtimeArguments=('"'+$dll+'"')
 if($CaptureDirectory){
  $capture=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../UiaStability/NativeCapture/bin/Release/net8.0/NativeCapture.dll')).Path
  $captureOutput=[IO.Path]::GetFullPath($CaptureDirectory)
  if(Test-Path -LiteralPath $captureOutput){throw 'Fresh native capture directory required'}
  $env:UIA_CAPTURE_TIMEOUT_SECONDS = '45'
  $runtimeArguments='"'+$capture+'" "'+$captureOutput+'" "'+(Get-Command dotnet).Source+'" -- "'+$dll+'"'
 }
 $process=Start-Process -FilePath (Get-Command dotnet).Source -ArgumentList $runtimeArguments -WorkingDirectory $root -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $root 'runtime.stdout.log') -RedirectStandardError (Join-Path $root 'runtime.stderr.log')
 try {
  if ($CaptureDirectory) {
   # The forensic vault verifies prior dumps before the target receives a PID.
   # Bound that preparation independently of the 45 seconds in NativeCapture.
   $journal = Join-Path $captureOutput 'capture.jsonl'
   $preflight = [Diagnostics.Stopwatch]::StartNew()
   while (!$process.HasExited -and !(Test-Path -LiteralPath $journal)) {
    if ($preflight.Elapsed.TotalSeconds -ge 120) { throw 'Generated runtime evidence preflight timed out' }
    $null = $process.WaitForExit(200)
   }
  }
  $outerTimeoutMs = if ($CaptureDirectory) { 90000 } else { 45000 }
  if (!$process.WaitForExit($outerTimeoutMs)) { throw 'Generated native runtime launcher timed out' }
  if ($CaptureDirectory) {
   $manifest = Join-Path $captureOutput 'result.json'
   if (!(Test-Path -LiteralPath $manifest)) { throw 'Generated native runtime has no capture result' }
   $captureResult = Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
   if ($captureResult.Captured -or $captureResult.CaptureFailed -or $captureResult.TimedOut -or $captureResult.ExitCode -ne 0) {
    throw "Generated native runtime failed under NativeCapture. See $manifest"
   }
  }
  if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $env:METADATA_RUNTIME_RESULT)) { throw 'Generated native runtime failed' }
 } finally {
  if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
  $process.Dispose()
 }
 $resultText=Get-Content -LiteralPath $env:METADATA_RUNTIME_RESULT -Raw
 Write-Output $resultText
 if(-not $resultText.StartsWith('PASS',[StringComparison]::Ordinal)){throw 'Generated native runtime assertions failed'}
}finally{
 $env:UIA_CAPTURE_TIMEOUT_SECONDS = $previousCaptureTimeout
 [IO.File]::WriteAllBytes($entry,$saved)
 if(Test-Path -LiteralPath $probe){Remove-Item -LiteralPath $probe}
 & dotnet build $project[0].FullName -c Release --no-restore -m:1 -v:q
}
