$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $compiler)) { throw 'Der .NET-Framework-C#-Compiler wurde nicht gefunden.' }
$sources = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' | ForEach-Object FullName
$references = @(
    'System.Windows.Forms.dll', 'System.Drawing.dll', 'System.Xml.dll', 'System.Security.dll',
    (Join-Path $PSScriptRoot 'Microsoft.ML.OnnxRuntime.dll'),
    (Join-Path $PSScriptRoot 'System.Memory.dll'),
    (Join-Path $PSScriptRoot 'System.Numerics.Tensors.dll'),
    (Join-Path $PSScriptRoot 'Tesseract.dll'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\netstandard.dll')
)
$arguments = @('/nologo', '/target:winexe', '/optimize+', ('/out:' + (Join-Path $PSScriptRoot 'IntercomRecorder.exe')))
$arguments += $references | ForEach-Object { '/reference:' + $_ }
$arguments += $sources
& $compiler $arguments
if ($LASTEXITCODE -ne 0) { throw 'Der Build ist fehlgeschlagen.' }
Write-Host 'IntercomRecorder.exe wurde erstellt.'
