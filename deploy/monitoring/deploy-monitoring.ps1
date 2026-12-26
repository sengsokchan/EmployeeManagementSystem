# Puts Prometheus and Grafana on the live server and updates the HR API, Payroll and Notification services.
# The gateway, the website, Caddy and the databases are not changed. Run "aws login" first. Safe to run again.
param([string]$Region = "ap-southeast-1", [string]$Stack = "hr-platform")
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$env:PATH += ";$env:LOCALAPPDATA\Programs\Amazon\AWSCLIV2"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path

function Invoke-Aws {
    $out = & aws @args --region $Region
    if ($LASTEXITCODE -ne 0) { throw "aws $($args[0]) $($args[1]) failed" }
    $out
}

$outputs = @{}
(Invoke-Aws cloudformation describe-stacks --stack-name $Stack --query "Stacks[0].Outputs" --output json | Out-String | ConvertFrom-Json) |
    ForEach-Object { $outputs[$_.OutputKey] = $_.OutputValue }
$id = $outputs.InstanceId

$work = Join-Path ([IO.Path]::GetTempPath()) "hr-monitoring-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
try {
    $bundle = Join-Path $work "monitoring.tgz"
    & "$env:SystemRoot\System32\tar.exe" -czf $bundle --exclude bin --exclude obj --exclude .env --exclude appsettings.Development.json `
        -C $root hr-api/src/HrApi hr-api/src/PayrollService hr-api/src/NotificationService hr-api/deploy/monitoring
    if ($LASTEXITCODE -ne 0) { throw "Packaging failed" }
    Invoke-Aws s3 cp $bundle "s3://$($outputs.Bucket)/monitoring.tgz" --only-show-errors
    $url = Invoke-Aws s3 presign "s3://$($outputs.Bucket)/monitoring.tgz" --expires-in 900

    $request = Join-Path $work "command.json"
    @{
        InstanceIds = @($id); DocumentName = "AWS-RunShellScript"; Comment = "HR Platform monitoring"
        Parameters = @{ executionTimeout = @("1800"); commands = @(
            "set -eu",
            'new=$(mktemp -d); trap ''rm -rf "$new"'' EXIT',
            "curl -fsS '$url' | tar -xz -C `"`$new`" --no-same-owner",
            'sed -i ''s/\r$//'' "$new/hr-api/deploy/monitoring/server-update.sh"',
            'bash "$new/hr-api/deploy/monitoring/server-update.sh" "$new"') }
    } | ConvertTo-Json -Depth 5 | Set-Content $request -Encoding utf8NoBOM
    $command = Invoke-Aws ssm send-command --cli-input-json "file://$request" --query Command.CommandId --output text
    Write-Host "Updating the server (a few minutes; the API restarts once, for a few seconds)..."
    do {
        Start-Sleep 5
        $result = Invoke-Aws ssm get-command-invocation --command-id $command --instance-id $id --output json | Out-String | ConvertFrom-Json
    } while ($result.Status -in "Pending", "InProgress", "Delayed")
    $result.StandardOutputContent
    if ($result.Status -ne "Success") { throw "Failed ($($result.Status)):`n$($result.StandardErrorContent)" }
    Write-Host "Done. Open the pages with: pwsh -File $root\local\open-live-monitoring.ps1"
} finally { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
