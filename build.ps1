$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$managed = "D:\Games\Cities - Skylines II\Cities2_Data\Managed"

$refs = @(
    "$root\lib\0Harmony.dll",
    "$managed\Game.dll",
    "$managed\Colossal.Logging.dll",
    "$managed\Colossal.Core.dll",
    "$managed\Unity.Entities.dll",
    "$managed\Unity.RenderPipelines.Core.Runtime.dll",
    "$managed\Unity.RenderPipelines.HighDefinition.Runtime.dll",
    "$managed\UnityEngine.CoreModule.dll",
    "$managed\UnityEngine.InputLegacyModule.dll",
    "$managed\Unity.InputSystem.dll",
    "$managed\netstandard.dll"
)

$args = @("/nologo", "/target:library", "/optimize+", "/warn:2", "/out:dist\IrisTunnelPassFix.dll")
foreach ($r in $refs) { $args += ("/r:" + $r) }
$args += (Get-ChildItem -LiteralPath "src" -Filter "*.cs" | ForEach-Object { "src\" + $_.Name })

& $csc @args
if ($LASTEXITCODE -ne 0) { Write-Host "编译失败 exit=$LASTEXITCODE"; exit $LASTEXITCODE }
Copy-Item -LiteralPath "$root\lib\0Harmony.dll" -Destination "$root\dist\0Harmony.dll" -Force
Write-Host "编译成功: $root\dist\IrisTunnelPassFix.dll"
Get-ChildItem -LiteralPath "dist" | Select-Object Name,Length
