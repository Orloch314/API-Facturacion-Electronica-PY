$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../SifenAPI.Web/SifenAPI.Web.csproj'
$demoKey = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$demoHash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData(
    [System.Text.Encoding]::UTF8.GetBytes($demoKey)))

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Sifen__Swagger = 'true'
$env:Sifen__Transmitir = 'false'
$env:Sifen__PermitirProduccion = 'false'
$env:Sifen__Clientes__0__Id = 'demo-local'
$env:Sifen__Clientes__0__ApiKeySha256 = $demoHash
$env:Sifen__Clientes__0__Contribuyentes__0__Ruc = '80000000'
$env:Sifen__Clientes__0__Contribuyentes__0__Dv = '5'

Write-Host "Swagger http://127.0.0.1:5180/swagger"
Write-Host "Clave temporal de la demostración $demoKey"
dotnet run --project $project --no-launch-profile -- --urls http://127.0.0.1:5180
