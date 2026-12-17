param(
    [Parameter(Mandatory=$true)][string]$Domain,
    [Parameter(Mandatory=$true)][string]$AdminPhone,
    [Parameter(Mandatory=$true)][string]$AdminEmail,
    [string]$OutputDirectory='.artifacts/deployment',
    [ValidateSet('Docker','Vercel')][string]$Target='Docker',
    [string]$DatabaseConnection=''
)
$ErrorActionPreference='Stop'
if($Target -eq 'Vercel' -and [string]::IsNullOrWhiteSpace($DatabaseConnection)){throw 'Vercel requires an external PostgreSQL connection string. Use SSL Mode=VerifyFull.'}
if($DatabaseConnection.Contains("`r") -or $DatabaseConnection.Contains("`n")){throw 'Database connection must fit on one environment-variable line.'}
if ($Domain -notmatch '^[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}$' -or $Domain.EndsWith('.invalid')) { throw 'Provide the actual HTTPS deployment domain.' }
if ($AdminPhone -notmatch '^\+[1-9][0-9]{7,14}$') { throw 'Admin phone must be international E.164 format.' }
if ($AdminEmail -notmatch '^[^\s@]+@[^\s@]+\.[^\s@]+$') { throw 'Provide a valid administrator email.' }
$destination=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath (Join-Path $destination '.env')){throw 'A configuration already exists. Never overwrite deployment keys.'}
[IO.Directory]::CreateDirectory($destination) | Out-Null
function New-RandomHex { [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) }
$ec=[Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $lines=@(
        "RR_DOMAIN=$Domain", "POSTGRES_PASSWORD=$(New-RandomHex)",
        "RR_MASTER_KEY=$([Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))",
        "RR_LEASE_PRIVATE_KEY=$([Convert]::ToBase64String($ec.ExportPkcs8PrivateKey()))",
        "RR_OWNER_PATH=$(New-RandomHex)", "RR_OWNER_PASSWORD=$(New-RandomHex)",
        "RR_BOOTSTRAP_PHONE=$AdminPhone", "RR_BOOTSTRAP_EMAIL=$AdminEmail", "RR_BOOTSTRAP_PASSWORD=$(New-RandomHex)",
        'RR_STORAGE_PATH=/srv/riyadh-archive/data','RR_RELEASE_PATH=/srv/riyadh-archive/releases',
        'RR_REGISTRATION_MODE=invite',
        'RR_WHATSAPP_TOKEN=','RR_WHATSAPP_PHONE_ID=','RR_WHATSAPP_TEMPLATE=','RR_WHATSAPP_API_VERSION=','RR_WHATSAPP_LANGUAGE=ar'
    )
    if($Target -eq 'Vercel') {
        $lines=@($lines | Where-Object {$_ -notmatch '^(POSTGRES_PASSWORD|RR_STORAGE_PATH|RR_RELEASE_PATH)='})
        $lines+=@('RR_HOSTING=vercel','RR_FILE_STORAGE=postgres','PORT=8080',"RR_DATABASE=$DatabaseConnection","CRON_SECRET=$(New-RandomHex)",'RR_DOWNLOAD_URL=')
    }
    [IO.File]::WriteAllLines((Join-Path $destination '.env'),$lines)
    @{ServerBaseUri="https://$Domain/";LeasePublicKey=[Convert]::ToBase64String($ec.ExportSubjectPublicKeyInfo())} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $destination 'client-config.json') -Encoding utf8
} finally { if($null -ne $ec){$ec.Dispose()} }
Write-Output "Created configuration in $destination. Store .env privately and back up its keys separately. No secrets were printed."
