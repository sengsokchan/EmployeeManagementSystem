# Prepares and starts the whole HR Platform locally with Docker Compose.
#  - creates .env (random local secrets) and .local/jwt-private.pem (RS256 signing key) on first run
#  - stops the older single-container setup (hr-local-api / hr-local-sql) because it uses the same database volume
#  - builds and starts every service, then waits until the gateway answers
# Re-running is safe: existing secrets and data are kept.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $root
New-Item -ItemType Directory -Force (Join-Path $root ".local") | Out-Null

function New-Secret([int]$bytes = 24) {
    $b = New-Object byte[] $bytes
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
    ([Convert]::ToBase64String($b)).Replace('+', 'A').Replace('/', 'B').TrimEnd('=')
}

$envFile = Join-Path $root ".env"
if (-not (Test-Path $envFile)) {
    @(
        "# Local-only secrets (not committed). Delete this file to generate new ones.",
        "SA_PASSWORD=Local_Dev_Only_7k!",
        "RABBITMQ_USER=hr",
        "RABBITMQ_PASSWORD=$(New-Secret)",
        "NOTIFICATION_CLIENT_SECRET=$(New-Secret 32)",
        "PARTNER_DEMO_SECRET=$(New-Secret 32)"
    ) | Set-Content $envFile -Encoding ascii
    Write-Host "Created .env with new local secrets"
}

$keyFile = Join-Path $root ".local/jwt-private.pem"
if (-not (Test-Path $keyFile)) {
    try {
        $pem = [Security.Cryptography.RSA]::Create(2048).ExportRSAPrivateKeyPem()   # PowerShell 7+
    } catch {
        $pem = (docker run --rm alpine:3.20 sh -c "apk add -q openssl >/dev/null && openssl genrsa 2048 2>/dev/null") -join "`n"
    }
    Set-Content $keyFile $pem -Encoding ascii -NoNewline
    Write-Host "Created RS256 signing key .local/jwt-private.pem"
}

docker info *> $null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Starting Docker Desktop..."
    Start-Process "C:\Program Files\Docker\Docker\Docker Desktop.exe"
    do { Start-Sleep 5; docker info *> $null } until ($LASTEXITCODE -eq 0)
}

docker volume inspect hr-local-sqldata *> $null
if ($LASTEXITCODE -ne 0) { docker volume create hr-local-sqldata | Out-Null }
foreach ($old in "hr-local-api", "hr-local-sql") {
    if (docker ps -aq -f "name=^$old$") { docker rm -f $old | Out-Null; Write-Host "Removed old container $old (data volume kept)" }
}

docker compose up -d --build
if ($LASTEXITCODE -ne 0) { throw "docker compose failed" }

Write-Host "Waiting for the gateway..."
for ($i = 0; $i -lt 60; $i++) {
    try { if ((Invoke-RestMethod http://localhost:5080/api/health -TimeoutSec 3).status -eq "ok") { break } } catch { }
    Start-Sleep 3
}
Write-Host ""
Write-Host "HR Platform is running:"
Write-Host "  API gateway      http://localhost:5080   (Swagger: http://localhost:5080/swagger)"
Write-Host "  SOAP WSDL        http://localhost:5080/soap/HrService.asmx?wsdl"
Write-Host "  RabbitMQ UI      http://localhost:15672  (user/password in .env)"
Write-Host "  Mail inbox       http://localhost:8025"
