param(
    [Parameter(Mandatory)][string]$Runner,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw "Evidence directory already exists: $out" }
New-Item -ItemType Directory -Path $out | Out-Null
$runnerPath = (Resolve-Path $Runner).Path
$dotnet = (Get-Command dotnet).Source
$capture = (Resolve-Path (Join-Path $PSScriptRoot '../UiaStability/NativeCapture/bin/Release/net8.0/NativeCapture.dll')).Path
$project = Join-Path $PSScriptRoot 'ProjectContextFixture/Application/Fixture.Application.csproj'
foreach ($count in 10, 50, 100, 500) {
    $folder = Join-Path $out $count
    New-Item -ItemType Directory -Path $folder | Out-Null
    $extra = Join-Path $folder 'AdditionalTypes.cs'
    $lines = @('namespace Fixture.Scale;')
    # The unexpanded fixture contributes nine concrete controls including one Window.
    for ($index = 1; $index -le ($count - 9); $index++) {
        $lines += "public class Control$index : Avalonia.Controls.Button { public string Label { get; set; } }"
    }
    $lines | Set-Content -LiteralPath $extra -Encoding UTF8
    & dotnet build $project --no-restore -c Release "-p:AdditionalTypesFile=$extra" -o "$folder/bin" -v:minimal *> "$folder/build.log"
    if ($LASTEXITCODE -ne 0) { throw "Fixture $count failed to build." }
    & $dotnet $capture "$folder/capture" $dotnet -- $runnerPath --phase7b-checks "$folder/bin" "$folder/results" *> "$folder/checks.log"
    $code = $LASTEXITCODE
    $code | Set-Content -LiteralPath "$folder/exit.txt"
    Get-Content -LiteralPath "$folder/checks.log" -Tail 2
    if ($code -ne 0) { throw "Fixture $count failed. See $folder/checks.log." }
}
