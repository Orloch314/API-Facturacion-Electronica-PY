param([string]$Destination = (Join-Path $PSScriptRoot '../SifenAPI.Core/Schemas/Official'))

$ErrorActionPreference = 'Stop'
$manifest = Join-Path $PSScriptRoot '../SifenAPI.Core/Schemas/sifen-v150.sha256'
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
foreach ($entry in Get-Content -LiteralPath $manifest) {
    if ($entry -notmatch '^([a-f0-9]{64})  ([A-Za-z0-9_.-]+\.xsd)$') {
        throw "Entrada inválida en el manifiesto XSD."
    }
    $expected = $Matches[1]
    $name = $Matches[2]
    $target = Join-Path $Destination $name
    if (Test-Path -LiteralPath $target) {
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $expected) {
            throw "El XSD local $name no coincide con el manifiesto."
        }
        continue
    }

    $pending = Join-Path $Destination ('.download-' + [Guid]::NewGuid().ToString('N'))
    try {
        $source = "https://ekuatia.set.gov.py/sifen/xsd/$name"
        Invoke-WebRequest -Uri $source -OutFile $pending -MaximumRedirection 0 -TimeoutSec 30
        if ((Get-FileHash -LiteralPath $pending -Algorithm SHA256).Hash -ne $expected) {
            throw "DNIT publicó una versión distinta de $name. Revise el cambio y su SHA-256."
        }
        Move-Item -LiteralPath $pending -Destination $target
    }
    finally {
        if (Test-Path -LiteralPath $pending) {
            Remove-Item -LiteralPath $pending
        }
    }
}
Write-Output 'Esquemas SIFEN verificados.'
