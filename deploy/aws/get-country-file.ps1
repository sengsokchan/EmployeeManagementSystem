# Downloads the free DB-IP "IP to Country Lite" file, which the security page uses to show countries.
# Run it once, and again every month or so for newer data, then deploy. Licence: CC BY 4.0, https://db-ip.com
param([string]$Month = (Get-Date -Format "yyyy-MM"))
$ErrorActionPreference = "Stop"
$folder = Join-Path $PSScriptRoot "geo"
New-Item -ItemType Directory -Force $folder | Out-Null
$packed = Join-Path $folder "country.csv.gz"
Invoke-WebRequest "https://download.db-ip.com/free/dbip-country-lite-$Month.csv.gz" -OutFile $packed
$in = [IO.File]::OpenRead($packed)
$zip = [IO.Compression.GZipStream]::new($in, [IO.Compression.CompressionMode]::Decompress)
$out = [IO.File]::Create((Join-Path $folder "country.csv"))
try { $zip.CopyTo($out) } finally { $out.Dispose(); $zip.Dispose(); $in.Dispose() }
Remove-Item $packed
$first = Get-Content (Join-Path $folder "country.csv") -TotalCount 1
if ($first -notmatch '^[0-9.]+,[0-9.]+,[A-Z]{2}$') { throw "The file does not have the expected format: $first" }
Write-Host "Country file saved. Deploy to use it."
