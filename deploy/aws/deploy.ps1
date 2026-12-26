# Creates the AWS server (first run) and deploys the current code to it. Run again to deploy a new version.
# Needs AWS CLI 2.32+ and a sign-in:  aws login
#   pwsh deploy.ps1                              temporary address based on the server's IP
#   pwsh deploy.ps1 -Site hr.bopta.dev,bopta.dev your own address(es); each DNS record must point to the server first
param(
    [string]$Site = "",
    [string]$Region = "ap-southeast-1",
    [ValidateSet("t3.medium", "c7i-flex.large", "m7i-flex.large")][string]$InstanceType = "c7i-flex.large",
    [string]$Stack = "hr-platform"
)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$here = $PSScriptRoot
$root = (Resolve-Path (Join-Path $here "..\..\..")).Path          # folder with hr-api, frontend-built and local

function Invoke-Aws {
    $out = & aws @args --region $Region
    if ($LASTEXITCODE -ne 0) { throw "aws $($args[0]) $($args[1]) failed" }
    $out
}

if (-not (Get-Command aws -ErrorAction SilentlyContinue)) { throw "AWS CLI is not installed." }
$account = Invoke-Aws sts get-caller-identity --query Account --output text
Write-Host "AWS account $account, region $Region"

# 1. Server. An existing one is never updated here: a newer Ubuntu image would replace it and lose its data.
$exists = (Invoke-Aws cloudformation list-stacks --output json | Out-String | ConvertFrom-Json).StackSummaries |
    Where-Object { $_.StackName -eq $Stack -and $_.StackStatus -ne "DELETE_COMPLETE" }
if (-not $exists) {
    Write-Host "Creating the server ($InstanceType)... this starts using your AWS credit."
    Invoke-Aws cloudformation deploy --stack-name $Stack --template-file (Join-Path $here "template.yaml") `
        --capabilities CAPABILITY_IAM --parameter-overrides "InstanceType=$InstanceType"
}
$outputs = @{}
(Invoke-Aws cloudformation describe-stacks --stack-name $Stack --query "Stacks[0].Outputs" --output json | Out-String | ConvertFrom-Json) |
    ForEach-Object { $outputs[$_.OutputKey] = $_.OutputValue }
$id = $outputs.InstanceId; $ip = $outputs.PublicIp; $bucket = $outputs.Bucket
if (-not $Site) { $Site = "$($ip.Replace('.', '-')).sslip.io" }
$sites = @($Site -split '[,\s]+' | Where-Object { $_ })
foreach ($name in $sites) {
    if ($name -notmatch '^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$') { throw "Not a valid site address: $name" }
    # Without the DNS record the HTTPS certificate request would fail, so stop before changing anything.
    if ($name -notlike "*.sslip.io") {
        $public = @((Resolve-DnsName $name -Type A -Server 1.1.1.1 -DnsOnly -ErrorAction SilentlyContinue).IPAddress)
        if ($public -notcontains $ip) { throw "The DNS record of $name must point to $ip first (now: '$($public -join ', ')')." }
    }
}
Write-Host "Server $id, IP $ip, site $(($sites | ForEach-Object { "https://$_" }) -join ', ')"

# 2. Package: source, website and freshly dated sample data. Local secrets (.env, .local) are not included.
$work = Join-Path ([IO.Path]::GetTempPath()) "hr-platform-$([guid]::NewGuid().ToString('N'))"
$sample = Join-Path $work "data\local\sample-data"
New-Item -ItemType Directory -Force $sample | Out-Null
Copy-Item (Join-Path $root "local\sample-data\make_sample_data.py") $sample
python (Join-Path $sample "make_sample_data.py")
if ($LASTEXITCODE -ne 0) { throw "Generating sample data failed" }
$bundle = Join-Path $work "bundle.tgz"
& "$env:SystemRoot\System32\tar.exe" -czf $bundle --exclude bin --exclude obj --exclude .git --exclude .env --exclude secrets.env --exclude jwt-private.pem --exclude appsettings.Development.json `
    -C $root hr-api/src hr-api/deploy frontend-built -C (Join-Path $work "data") local/sample-data/sample-data.sql
if ($LASTEXITCODE -ne 0) { throw "Packaging failed" }

# 3. Upload, then give the server a link that works for 15 minutes.
Invoke-Aws s3 cp $bundle "s3://$bucket/bundle.tgz" --only-show-errors
$url = Invoke-Aws s3 presign "s3://$bucket/bundle.tgz" --expires-in 900

Write-Host "Waiting for the server to accept commands..."
for ($i = 0; $i -lt 60; $i++) {
    $ping = Invoke-Aws ssm describe-instance-information --filters "Key=InstanceIds,Values=$id" --query "InstanceInformationList[0].PingStatus" --output text
    if ($ping -eq "Online") { break }
    Start-Sleep 5
}
if ($ping -ne "Online") { throw "The server is not reachable through Systems Manager. Is it stopped?" }

# 4. Install or update. Building takes several minutes the first time.
$request = @{
    InstanceIds = @($id); DocumentName = "AWS-RunShellScript"; Comment = "HR Platform deploy"
    Parameters = @{
        executionTimeout = @("2400")
        commands = @(
            "set -eu",
            "mkdir -p /opt/hr-platform",
            "curl -fsS -o /tmp/bundle.tgz '$url'",
            "tar -xzf /tmp/bundle.tgz -C /opt/hr-platform --no-same-owner",
            "sed -i 's/\r`$//' /opt/hr-platform/hr-api/deploy/aws/*.sh",
            "bash /opt/hr-platform/hr-api/deploy/aws/server-setup.sh $($sites -join ' ')"
        )
    }
}
$requestFile = Join-Path $work "command.json"
$request | ConvertTo-Json -Depth 5 | Set-Content $requestFile -Encoding utf8NoBOM
$command = Invoke-Aws ssm send-command --cli-input-json "file://$requestFile" --query "Command.CommandId" --output text
Write-Host "Installing on the server (5-15 minutes the first time)..."
do {
    Start-Sleep 10
    $result = Invoke-Aws ssm get-command-invocation --command-id $command --instance-id $id --output json | Out-String | ConvertFrom-Json
} while ($result.Status -in "Pending", "InProgress", "Delayed")
$result.StandardOutputContent
if ($result.Status -ne "Success") { throw "Deployment failed ($($result.Status)):`n$($result.StandardErrorContent)" }

# 5. Check from the outside, including the HTTPS certificate.
$waiting = $sites
for ($i = 0; $i -lt 24 -and $waiting; $i++) {
    if ($i) { Start-Sleep 5 }
    $waiting = @($waiting | Where-Object {
        try { $ok = (Invoke-RestMethod "https://$_/api/health" -TimeoutSec 5).status -eq "ok" } catch { $ok = $false }
        if ($ok) { Write-Host "Live: https://$_" }
        -not $ok
    })
}
if (-not $waiting) { return }
$name = $waiting[0]
$seen = (Resolve-DnsName $name -Type A -ErrorAction SilentlyContinue).IPAddress -join ", "
throw ("The services run on the server, but this computer cannot open https://$name. Here the name resolves to '$seen'; it should be $ip. " +
    "If the DNS record is correct, this network may be blocking the address (some office filters block sslip.io).")
