<#
.SYNOPSIS
    Creates or updates everything bibliotaph.munkyc.dev runs on in Azure.

.DESCRIPTION
    Run it from the repository root, signed in with az login to the subscription that holds the Container Apps
    environment. Every step checks what's already there, so running it again only fills in what's missing and refreshes
    the app's settings.

    It makes, in its own resource group: a user-assigned identity the app runs as, a storage account (Litestream's
    replica, the Data Protection key ring, covers and weekly backups), a Key Vault (the key that wraps the key ring, and the client
    secrets), the Microsoft app registration OneDrive is connected through, the container app (one replica, never
    scaled), and the app registration GitHub Actions deploys with. It reuses an existing Container Apps environment.

    People sign in through Auth0. Its tenant and Regular Web Application are made in Auth0's dashboard, with the URLs
    this script prints; then -Auth0Domain and -Auth0ClientId set them here, and the client secret is asked for once.

    The image comes from GitHub's container registry, where CI pushes one for every push to main. The app pulls it
    without signing in, so the package must be public: on GitHub, the package's settings, Change visibility.

    The names of the existing environment and its group are listed by:
        az containerapp env list --query "[].{name:name, group:resourceGroup}" -o table

.EXAMPLE
    ./infra/setup.ps1 -Environment <environment> -EnvironmentResourceGroup <environment's group>

.EXAMPLE
    # Once the DNS records it printed have propagated:
    ./infra/setup.ps1 -Environment <environment> -EnvironmentResourceGroup <environment's group> -BindDomain

.EXAMPLE
    # A new Google Drive client secret and Books API key, and a new client secret for OneDrive, in place of the kept ones:
    ./infra/setup.ps1 -Environment <environment> -EnvironmentResourceGroup <environment's group> -Replace GoogleDrive, GoogleBooks, Microsoft
#>
#Requires -Version 7.3
# Every setting is named, so a stray word, such as a ">>" pasted from a continued prompt, which PowerShell reads as a
# redirection, stops the script rather than becoming the next setting.
[CmdletBinding(PositionalBinding = $false)]
param(
    # The existing Container Apps environment, and its resource group.
    [Parameter(Mandatory)] [string] $Environment,
    [Parameter(Mandatory)] [string] $EnvironmentResourceGroup,

    [string] $ResourceGroup = 'rg-bibliotaph',
    [string] $StorageAccount = 'stbibliotaph',
    [string] $KeyVault = 'kv-bibliotaph',
    [string] $Identity = 'id-bibliotaph',
    [string] $App = 'bibliotaph-app',

    # The address people use, which the site's own links carry. Without it, the one the app runs with stays, or else
    # bibliotaph.munkyc.dev.
    [string] $Domain,
    # The other addresses the app answers at. Their sign-in and storage callbacks are kept beside the domain's: connected
    # PCs use bibliotaph.online for good, and a sign-in ends at the address it began at. Whether pages opened there move
    # to the domain is the app's own setting (Server__FormerHosts__0 and on), which this script leaves as it is.
    [string[]] $OtherDomains = @('bibliotaph.online', 'bibliotaph.munkyc.dev'),
    # The Bibliotaph API's identifier in Auth0. It looks like an address but is only a name, which every token Nornis
    # gets carries, so it stays when the domain changes.
    [string] $ApiAudience = 'https://bibliotaph.online/api',

    [string] $GitHubRepository = 'munkycdev/bibliotaph',
    # The image CI pushes to GitHub's container registry, without its tag.
    [string] $Image = 'ghcr.io/munkycdev/bibliotaph-server',

    # The Auth0 tenant's domain (its custom domain, auth.munkyc.dev, once that is verified, or else the tenant's own,
    # such as munkyc.us.auth0.com) and its Regular Web Application's client ID, from the application's Settings in Auth0's
    # dashboard. Its client secret is asked for once and kept in Key Vault, and asked for again when the client ID
    # changes. Once set, a later run without them keeps them.
    [string] $Auth0Domain,
    [string] $Auth0ClientId,

    # The Dropbox app's App key, from its Settings in Dropbox's App Console. Its App secret is asked for once and kept
    # in Key Vault. Once set, a later run without it keeps it.
    [string] $DropboxAppKey,

    # The Google Cloud OAuth client's Client ID (a Web application client). Its client secret is asked for once and kept
    # in Key Vault. Once set, a later run without it keeps it.
    [string] $GoogleClientId,

    # Asks once for a Google Cloud API key restricted to the Books API, kept in Key Vault, so lookups ask Google Books
    # for a book Open Library doesn't know. Once set, a later run without it keeps it.
    [switch] $GoogleBooksKey,

    # Asks once for the token of the app registered at boardgamegeek.com/applications, kept in Key Vault, so lookups ask
    # RPGGeek first. Once set, a later run without it keeps it.
    [switch] $RpgGeekToken,

    # Nornis's web origin (https://nornis.app), its API's public address, and its API's identifier in Auth0, which the
    # nornis storage connection asks for. With all three, Nornis can connect to Bibliotaph; the Bibliotaph API's
    # identifier is -ApiAudience. The host Nornis's file links point at (its blob storage, such as
    # <account>.blob.core.windows.net) lets the reader open books uploaded to a world, and gets a CORS rule for this site
    # added to that account's Blob service. Once set, a later run without them keeps them.
    [string] $NornisOrigin,
    [string] $NornisApiBase,
    [string] $NornisApiAudience,
    [string] $NornisBlobHost,

    # Asks again for these secrets and replaces them in Key Vault, rather than keeping the ones it has: Microsoft makes
    # the OneDrive app registration a new client secret; the rest ask for theirs, with the IDs the app already has
    # unless they're given too. A new Dropbox or Google ID, or Auth0 client ID, asks for its secret anyway.
    [ValidateSet('Microsoft', 'Auth0', 'Dropbox', 'GoogleDrive', 'GoogleBooks', 'RpgGeek')] [string[]] $Replace = @(),

    # Adds the domains, and www for one with nothing before its name, to the app and issues managed certificates. Needs the DNS records in place first.
    [switch] $BindDomain
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Step([string] $text) { Write-Host "`n== $text" -ForegroundColor Cyan }

function Json { $args[0] | ConvertFrom-Json }

# az prints "not found" errors for things that don't exist yet; those return $null here instead of stopping the script.
# Any other failure stops it with az's own message, since taking it for "not there" would go on to create something
# that is.
function Find {
    $PSNativeCommandUseErrorActionPreference = $false
    $errors = (New-TemporaryFile).FullName
    try {
        $result = az @args 2>$errors
        $message = Get-Content $errors -Raw
    }
    finally { Remove-Item $errors }
    if ($LASTEXITCODE -ne 0) {
        if ($message -match 'NotFound|not found|does not exist') { return $null }
        throw "az $($args -join ' ') failed: $message"
    }
    if (-not $result) { return $null }
    $result | ConvertFrom-Json
}

# Asks GitHub's registry for the image as anyone would, with an anonymous pull token.
function ImageIsPullable([string] $reference) {
    $name, $tag = ($reference -replace '^ghcr\.io/', '') -split ':', 2
    try {
        $token = (Invoke-RestMethod "https://ghcr.io/token?scope=repository:${name}:pull").token
        $accept = 'application/vnd.oci.image.index.v1+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json'
        Invoke-WebRequest -Method Head "https://ghcr.io/v2/$name/manifests/$tag" -Headers @{ Authorization = "Bearer $token"; Accept = $accept } | Out-Null
        return $true
    }
    catch { return $false }
}

# az on Windows is a batch file, so cmd reads its arguments first: a query with brackets or pipes but no spaces isn't
# quoted, and cmd stops at them. Those filters are done here instead.
function Grant([string] $principalId, [string] $principalType, [string] $role, [string] $scope) {
    $existing = Json (az role assignment list --assignee $principalId --role $role --scope $scope -o json)
    if ($existing) { return }
    az role assignment create --assignee-object-id $principalId --assignee-principal-type $principalType `
        --role $role --scope $scope -o none
    Write-Host "  granted $role"
}

# Role assignments take a little while to reach Key Vault's data plane.
function Retry([scriptblock] $action) {
    for ($attempt = 1; ; $attempt++) {
        try { return & $action }
        catch {
            if ($attempt -ge 12) { throw }
            Write-Host "  waiting for access to apply ($attempt)..."
            Start-Sleep -Seconds 10
        }
    }
}

Step 'Container Apps environment'
$cae = Json (az containerapp env show -n $Environment -g $EnvironmentResourceGroup `
    --query '{id:id, location:location, ip:properties.staticIp, verification:properties.customDomainConfiguration.customDomainVerificationId}' -o json)
$location = ($cae.location -replace ' ', '').ToLowerInvariant()
Write-Host "  $Environment in $location"

Step 'Resource group'
az group create -n $ResourceGroup -l $location -o none

Step 'Identity the app runs as'
$id = Json (az identity create -n $Identity -g $ResourceGroup -l $location --query '{id:id, clientId:clientId, principalId:principalId}' -o json)

Step 'Storage: database replicas, the key ring, covers and backups'
if (-not (Find storage account show -n $StorageAccount -g $ResourceGroup --query id)) {
    az storage account create -n $StorageAccount -g $ResourceGroup -l $location --sku Standard_LRS --kind StorageV2 `
        --min-tls-version TLS1_2 --allow-blob-public-access false --allow-shared-key-access false -o none
}
$storageId = az storage account show -n $StorageAccount -g $ResourceGroup --query id -o tsv
foreach ($container in 'replica', 'keys', 'covers', 'backups') {
    az storage container-rm create --storage-account $storageId -n $container -o none
}
Grant $id.principalId ServicePrincipal 'Storage Blob Data Contributor' $storageId

Step 'Key Vault: the key-ring key and sign-in secrets'
if (-not (Find keyvault show -n $KeyVault -g $ResourceGroup --query id)) {
    az keyvault create -n $KeyVault -g $ResourceGroup -l $location --enable-rbac-authorization true -o none
}
$vaultId = az keyvault show -n $KeyVault -g $ResourceGroup --query id -o tsv
$me = az ad signed-in-user show --query id -o tsv
Grant $me User 'Key Vault Administrator' $vaultId
Grant $id.principalId ServicePrincipal 'Key Vault Crypto User' $vaultId
Grant $id.principalId ServicePrincipal 'Key Vault Secrets User' $vaultId
Retry {
    if (-not (Find keyvault key show --vault-name $KeyVault -n dataprotection)) {
        az keyvault key create --vault-name $KeyVault -n dataprotection --kty RSA --size 3072 -o none
    }
}

function SecretExists([string] $name) { [bool] (Find keyvault secret show --vault-name $KeyVault -n $name --query id) }
function Plain([securestring] $secret) { [System.Net.NetworkCredential]::new('', $secret).Password }

# The secrets this run wrote, each with its new version's id. The app would pick up a new version by itself only within
# half an hour, so this run points it at the version just written and restarts it.
$written = @{}
function WriteSecret([string] $name, [string] $value) {
    $script:written[$name] = az keyvault secret set --vault-name $KeyVault -n $name --value $value --query id -o tsv
}
function SecretRef([string] $name) {
    $uri = $written[$name] ?? "https://$KeyVault.vault.azure.net/secrets/$name"
    "$name=keyvaultref:$uri,identityref:$($id.id)"
}
function KnownSetting([string] $name) {
    @(Find containerapp show -n $App -g $ResourceGroup --query 'properties.template.containers[0].env' -o json |
        Where-Object name -eq $name).value
}

$knownOrigin = KnownSetting 'Server__PublicOrigin'
$Domain = $Domain ? $Domain : $knownOrigin ? ([uri] $knownOrigin).Host : 'bibliotaph.munkyc.dev'
$domains = @(@($Domain) + $OtherDomains | Select-Object -Unique)
# The addresses to give a service for one of the app's paths: one for each domain.
function Addresses([string] $path) { ($domains | ForEach-Object { "https://$_$path" }) -join ', ' }

Step 'OneDrive app registration'
$signIn = Find ad app list --display-name 'Bibliotaph' --query "[?displayName=='Bibliotaph'] | [0].{appId:appId, id:id}" -o json
# It connects people's OneDrive, here and on a developer's machine; signing in is Auth0's.
$redirects = foreach ($origin in @($domains | ForEach-Object { "https://$_" }) + 'https://localhost:5179') { "$origin/storage/callback/onedrive" }
if (-not $signIn) {
    $signIn = Json (az ad app create --display-name 'Bibliotaph' --sign-in-audience AzureADMultipleOrgs `
        --web-redirect-uris @redirects --query '{appId:appId, id:id}' -o json)
}
else {
    az ad app update --id $signIn.id --web-redirect-uris @redirects
}
# Personal accounts need v2 tokens, which can only be set once the registration exists. A new registration has no api
# section for az ad app update --set to change, so this goes to Graph, with the body in a file to keep it from cmd.
function PatchSignIn([hashtable] $change) {
    $file = New-TemporaryFile
    $change | ConvertTo-Json -Depth 3 | Set-Content $file
    az rest --method PATCH --uri "https://graph.microsoft.com/v1.0/applications/$($signIn.id)" --headers 'Content-Type=application/json' `
        --body "@$file" -o none
    Remove-Item $file
}
$registration = Json (az ad app show --id $signIn.id --query '{version:api.requestedAccessTokenVersion, audience:signInAudience}' -o json)
if ($registration.version -ne 2) { PatchSignIn @{ api = @{ requestedAccessTokenVersion = 2 } } }
if ($registration.audience -ne 'AzureADandPersonalMicrosoftAccount') { PatchSignIn @{ signInAudience = 'AzureADandPersonalMicrosoftAccount' } }
if ($Replace -contains 'Microsoft' -or -not (SecretExists 'auth-microsoft')) {
    # Appended, so the secret the app runs with now keeps working until the restart below; older ones stay listed under
    # the registration's Certificates & secrets until they expire or are deleted there.
    $password = az ad app credential reset --id $signIn.id --append --display-name $Domain --years 2 --query password -o tsv
    WriteSecret 'auth-microsoft' $password
    Remove-Variable password
}

# The secret keeps the name it had when this registration signed people in too.
$providers = @("Storage__OneDrive__ClientId=$($signIn.appId)", 'Storage__OneDrive__ClientSecret=secretref:auth-microsoft')
$secrets = @(SecretRef 'auth-microsoft')

Step 'Auth0 sign-in'
$knownClient = KnownSetting 'Auth__auth0__ClientId'
if ($Replace -contains 'Auth0' -and -not $Auth0ClientId) {
    if (-not $knownClient) { throw 'There is no Auth0 secret to replace yet: give -Auth0Domain and -Auth0ClientId.' }
    $Auth0Domain = $Auth0Domain ? $Auth0Domain : (KnownSetting 'Auth__auth0__Domain')
    $Auth0ClientId = $knownClient
}
if ($Auth0Domain -or $Auth0ClientId) {
    if (-not ($Auth0Domain -and $Auth0ClientId)) { throw 'Give both -Auth0Domain and -Auth0ClientId.' }
    $Auth0Domain = $Auth0Domain -replace '^https://', '' -replace '/+$', ''
    # A different application, such as one in another tenant, has its own secret.
    if ($Replace -contains 'Auth0' -or -not (SecretExists 'auth0') -or ($knownClient -and $knownClient -ne $Auth0ClientId)) {
        WriteSecret 'auth0' (Plain (Read-Host "  Client secret for $Auth0ClientId" -AsSecureString))
    }
    $providers += "Auth__auth0__Domain=$Auth0Domain", "Auth__auth0__ClientId=$Auth0ClientId", 'Auth__auth0__ClientSecret=secretref:auth0'
}
# The secret reference stays while the app's settings name it, which a run without the switches leaves as they were.
if (SecretExists 'auth0') { $secrets += SecretRef 'auth0' }
Write-Host "  In Auth0, the application's Allowed Callback URLs: $(Addresses '/auth/callback/auth0'), https://localhost:5179/auth/callback/auth0"
Write-Host "  Allowed Logout URLs: $(Addresses '/'), https://localhost:5179/"
if (-not $Auth0Domain -and -not (SecretExists 'auth0')) {
    Write-Host '  Nobody can sign in until this runs with -Auth0Domain and -Auth0ClientId.' -ForegroundColor Yellow
}

Step 'Dropbox'
# A storage app's settings and secret, kept as Auth0's are: the ID is given once, the secret asked for once.
function StorageApp([string] $name, [string] $section, [string] $clientId, [string] $prompt) {
    $secretName = "storage-$($name.ToLowerInvariant())"
    $known = KnownSetting "Storage__${section}__ClientId"
    if (-not $clientId) { $clientId = $known }
    if (-not $clientId) {
        if ($Replace -contains $name) { throw "There is no $name secret to replace yet: give its ID." }
        return $false
    }
    # A new app, or a new client in the same one, has its own secret.
    if ($Replace -contains $name -or -not (SecretExists $secretName) -or ($known -and $known -ne $clientId)) {
        WriteSecret $secretName (Plain (Read-Host "  $prompt" -AsSecureString))
    }
    $script:providers += "Storage__${section}__ClientId=$clientId", "Storage__${section}__ClientSecret=secretref:$secretName"
    $script:secrets += SecretRef $secretName
    return $true
}
if (-not (StorageApp 'Dropbox' 'Dropbox' $DropboxAppKey "App secret for Dropbox app $DropboxAppKey")) {
    Write-Host '  Dropbox can be connected once this runs with -DropboxAppKey.' -ForegroundColor Yellow
}
Write-Host "  In Dropbox's App Console: Scoped access, Full Dropbox; permissions account_info.read, files.metadata.read, files.content.read"
Write-Host "  Redirect URIs $(Addresses '/storage/callback/dropbox'); Webhook URIs $(Addresses '/storage/notifications/dropbox')"

Step 'Google Drive'
if (-not (StorageApp 'GoogleDrive' 'GoogleDrive' $GoogleClientId "Client secret for Google OAuth client $GoogleClientId")) {
    Write-Host '  Google Drive can be connected once this runs with -GoogleClientId.' -ForegroundColor Yellow
}
Write-Host "  In Google Cloud: enable the Google Drive API; OAuth consent screen with the scope .../auth/drive.readonly, published"
Write-Host "  (In production), since a Testing app's sign-ins lapse after 7 days. Web client redirect URIs $(Addresses '/storage/callback/googledrive')"

# The reader reads a Nornis book's byte ranges straight from Nornis's blob storage, from this site's origin: without a
# CORS rule for it there, the browser blocks every read and the book can't be opened. Nornis's own provisioning adds the
# rule only in one of its set-ups, so it's made sure of here. Only a rule for this origin is added; the account's other
# rules stay as they are. The account's key access may be off, so the rules are read and written through Azure Resource
# Manager.
function AllowReadsFrom([string] $blobHost, [string] $origin) {
    $rule = "GET, HEAD and OPTIONS from $origin, with the Range header, exposing Content-Range, Content-Length and Accept-Ranges"
    $account = if ($blobHost -match '^([a-z0-9]{3,24})\.blob\.core\.windows\.net$') {
        $name = $Matches[1]
        Json (az storage account list -o json) | Where-Object name -eq $name
    }
    if (-not $account) {
        Write-Host "  $blobHost isn't a storage account this sign-in can see: allow $rule in its CORS rules." -ForegroundColor Yellow
        return
    }
    $service = "https://management.azure.com$($account.id)/blobServices/default?api-version=2023-05-01"
    try { $properties = (Json (az rest --method get --url $service -o json)).properties }
    catch {
        Write-Host "  $($account.name)'s CORS rules couldn't be read: allow $rule in them." -ForegroundColor Yellow
        return
    }
    $rules = @($properties.cors.corsRules | Where-Object { $_ })
    # A rule may name the origin, or cover it with a wildcard such as https://*.munkyc.dev or *.
    if ($rules.allowedOrigins | Where-Object { $origin -like $_ }) { return }
    $rules += [pscustomobject]@{
        allowedOrigins  = @($origin)
        allowedMethods  = @('GET', 'HEAD', 'OPTIONS')
        allowedHeaders  = @('Range', 'If-Match', 'If-None-Match', 'If-Modified-Since')
        exposedHeaders  = @('Content-Range', 'Content-Length', 'Accept-Ranges', 'ETag', 'Last-Modified')
        maxAgeInSeconds = 3600
    }
    $properties | Add-Member -NotePropertyName cors -NotePropertyValue ([pscustomobject]@{ corsRules = $rules }) -Force
    $body = New-TemporaryFile
    try {
        @{ properties = $properties } | ConvertTo-Json -Depth 10 | Set-Content $body.FullName -Encoding utf8NoBOM
        az rest --method put --url $service --body "@$($body.FullName)" -o none
        Write-Host "  allowed $rule in $($account.name)'s CORS rules"
    }
    catch { Write-Host "  $($account.name)'s CORS rules couldn't be changed: allow $rule in them." -ForegroundColor Yellow }
    finally { Remove-Item $body }
}

Step 'Nornis'
# Plain settings, no secret: the grant is made with Bibliotaph's own Auth0 application.
$NornisOrigin = $NornisOrigin ? $NornisOrigin.TrimEnd('/') : (KnownSetting 'Nornis__Origin')
$NornisApiBase = $NornisApiBase ? $NornisApiBase : (KnownSetting 'Nornis__ApiBase')
$NornisApiAudience = $NornisApiAudience ? $NornisApiAudience : (KnownSetting 'Storage__Nornis__Audience')
$NornisBlobHost = $NornisBlobHost ? ([uri]"https://$($NornisBlobHost -replace '^https?://', '')").Host : (KnownSetting 'Storage__Nornis__BlobHost')
if ($NornisOrigin -and $NornisApiBase -and $NornisApiAudience) {
    $providers += "Nornis__Audience=$ApiAudience", "Nornis__Origin=$NornisOrigin", "Nornis__ApiBase=$NornisApiBase",
        "Storage__Nornis__Audience=$NornisApiAudience"
    if ($NornisBlobHost) {
        $providers += "Storage__Nornis__BlobHost=$NornisBlobHost"
        foreach ($name in $domains) { AllowReadsFrom $NornisBlobHost "https://$name" }
    }
    else { Write-Host "  The reader can't open books uploaded to Nornis until this runs with -NornisBlobHost." -ForegroundColor Yellow }
    Write-Host "  In Auth0: the API $ApiAudience with scopes books:read, tickets:write and worlds:write; the application's"
    Write-Host "  callback URLs $(Addresses '/storage/callback/nornis') and the Refresh Token grant, with rotation"
}
else {
    Write-Host '  Nornis can connect once this runs with -NornisOrigin, -NornisApiBase and -NornisApiAudience.' -ForegroundColor Yellow
}

Step 'Google Books'
if ($Replace -contains 'GoogleBooks' -or ($GoogleBooksKey -and -not (SecretExists 'lookup-googlebooks'))) {
    WriteSecret 'lookup-googlebooks' (Plain (Read-Host '  API key for the Books API' -AsSecureString))
}
if (SecretExists 'lookup-googlebooks') {
    $providers += 'Lookups__GoogleBooks__ApiKey=secretref:lookup-googlebooks'
    $secrets += SecretRef 'lookup-googlebooks'
    Write-Host '  Lookups ask Google Books after Open Library'
}
else {
    Write-Host '  Lookups ask Open Library only until this runs with -GoogleBooksKey.' -ForegroundColor Yellow
}
Write-Host "  In Google Cloud: enable the Books API; an API key with API restrictions set to the Books API only"

Step 'RPGGeek'
if ($Replace -contains 'RpgGeek' -or ($RpgGeekToken -and -not (SecretExists 'lookup-rpggeek'))) {
    WriteSecret 'lookup-rpggeek' (Plain (Read-Host '  Token of the app registered with BoardGameGeek' -AsSecureString))
}
if (SecretExists 'lookup-rpggeek') {
    $providers += 'Lookups__RpgGeek__Token=secretref:lookup-rpggeek'
    $secrets += SecretRef 'lookup-rpggeek'
    Write-Host '  Lookups ask RPGGeek first'
}
else {
    Write-Host '  Lookups ask RPGGeek once this runs with -RpgGeekToken.' -ForegroundColor Yellow
}
Write-Host "  At boardgamegeek.com/applications: the app's Tokens"

$settings = @(
    "REPLICA_URL=abs://$StorageAccount@replica"
    # Litestream finds the user-assigned identity through this; the server is told it directly.
    "AZURE_CLIENT_ID=$($id.clientId)"
    "Server__ManagedIdentityClientId=$($id.clientId)"
    "Server__KeyRingBlob=https://$StorageAccount.blob.core.windows.net/keys/keyring.xml"
    "Server__KeyRingKey=https://$KeyVault.vault.azure.net/keys/dataprotection"
    "Server__CoverContainer=https://$StorageAccount.blob.core.windows.net/covers"
    "Server__BackupContainer=https://$StorageAccount.blob.core.windows.net/backups"
    "Server__PublicOrigin=https://$Domain"
) + $providers

Step 'Container app'
if (-not (Find containerapp show -n $App -g $ResourceGroup --query id)) {
    # The first image is the one CI pushed for main; each later push to main rolls the app onto its own.
    $image = "${Image}:main"
    if (-not (ImageIsPullable $image)) {
        throw "$image can't be pulled without signing in. Push to main so CI publishes it, then make the package public on GitHub (its settings, Change visibility)."
    }
    # One replica, never more and never none: each library's SQLite files have exactly one writer, and the disk
    # under /data is only a working copy that Litestream restores from Blob storage.
    az containerapp create -n $App -g $ResourceGroup --environment $cae.id --image $image --user-assigned $id.id `
        --ingress external --target-port 8080 --min-replicas 1 --max-replicas 1 --cpu 0.75 --memory 1.5Gi `
        --secrets @secrets --env-vars @settings -o none
}
else {
    az containerapp secret set -n $App -g $ResourceGroup --secrets @secrets -o none
    az containerapp update -n $App -g $ResourceGroup --set-env-vars @settings -o none
    # Microsoft and Google signed people in directly before Auth0 did, and Box could be connected until it was dropped.
    $old = @(az containerapp show -n $App -g $ResourceGroup --query 'properties.template.containers[0].env[].name' -o json | ConvertFrom-Json |
        Where-Object { $_ -like 'Auth__microsoft__*' -or $_ -like 'Auth__google__*' -or $_ -like 'Storage__Box__*' })
    if ($old) { az containerapp update -n $App -g $ResourceGroup --remove-env-vars @old -o none }
    $oldSecrets = @(az containerapp secret list -n $App -g $ResourceGroup --query '[].name' -o json | ConvertFrom-Json | Where-Object { $_ -eq 'storage-box' })
    if ($oldSecrets) { az containerapp secret remove -n $App -g $ResourceGroup --secret-names @oldSecrets -o none }
    # A changed secret alone makes no new revision, so the running one reads its settings again.
    if ($written.Count) {
        $revision = az containerapp show -n $App -g $ResourceGroup --query properties.latestRevisionName -o tsv
        az containerapp revision restart -n $App -g $ResourceGroup --revision $revision -o none
        Write-Host "  Restarted $revision with the new $($written.Keys -join ', ')"
    }
}
$appId = az containerapp show -n $App -g $ResourceGroup --query id -o tsv
$fqdn = az containerapp show -n $App -g $ResourceGroup --query properties.configuration.ingress.fqdn -o tsv
Write-Host "  running at https://$fqdn"

Step 'Domains'
# A name of its own, such as bibliotaph.online, has A records for itself and www; one under another, a CNAME.
$hostnames = foreach ($name in $domains) {
    if ($name.Split('.').Count -gt 2) { @{ name = $name; proof = 'CNAME' } }
    else { @{ name = $name; proof = 'HTTP' }; @{ name = "www.$name"; proof = 'HTTP' } }
}
$bindings = @(Json (az containerapp hostname list -n $App -g $ResourceGroup -o json))
$unbound = @($hostnames | Where-Object { ($bindings | Where-Object name -eq $_.name).bindingType -ne 'SniEnabled' })
if (-not $unbound) { Write-Host "  $($hostnames.name -join ', ') have their certificates" }
elseif ($BindDomain) {
    foreach ($hostname in $unbound) {
        if (-not ($bindings | Where-Object name -eq $hostname.name)) { az containerapp hostname add -n $App -g $ResourceGroup --hostname $hostname.name -o none }
        az containerapp hostname bind -n $App -g $ResourceGroup --hostname $hostname.name --environment $cae.id `
            --validation-method $hostname.proof -o none
        Write-Host "  $($hostname.name) bound with a managed certificate"
    }
}
else {
    Write-Host '  DNS records (then run again with -BindDomain):'
    foreach ($hostname in $unbound) {
        $record = $hostname.proof -eq 'CNAME' ? "CNAME  $($hostname.name)  $fqdn" : "A      $($hostname.name)  $($cae.ip)"
        Write-Host "    $record"
        Write-Host "    TXT    asuid.$($hostname.name)  $($cae.verification)"
    }
}

Step 'GitHub Actions deploy identity'
$deploy = Find ad app list --display-name 'Bibliotaph deploy' --query "[?displayName=='Bibliotaph deploy'] | [0].{appId:appId, id:id}" -o json
if (-not $deploy) {
    $deploy = Json (az ad app create --display-name 'Bibliotaph deploy' --query '{appId:appId, id:id}' -o json)
}
$deployPrincipal = Find ad sp show --id $deploy.appId --query id -o json
if (-not $deployPrincipal) { $deployPrincipal = Json (az ad sp create --id $deploy.appId --query id -o json) }
# GitHub's tokens may name the repository with its owner's and its own IDs ("repo:owner@1/name@2:...") rather than by
# name alone, so main is trusted under both spellings. The IDs also keep a renamed or re-created repository out.
$repo = Json (gh api "repos/$GitHubRepository")
$owner, $name = $GitHubRepository.Split('/')
$subjects = [ordered]@{
    'main' = "repo:${GitHubRepository}:ref:refs/heads/main"
    'main-ids' = "repo:$owner@$($repo.owner.id)/$name@$($repo.id):ref:refs/heads/main"
}
foreach ($credential in $subjects.GetEnumerator()) {
    $federated = az ad app federated-credential list --id $deploy.id --query "[?subject=='$($credential.Value)'] | length(@)" -o tsv
    if ($federated -ne '0') { continue }
    $file = New-TemporaryFile
    @{ name = $credential.Key; issuer = 'https://token.actions.githubusercontent.com'; subject = $credential.Value; audiences = @('api://AzureADTokenExchange') } |
        ConvertTo-Json | Set-Content $file
    az ad app federated-credential create --id $deploy.id --parameters "@$file" -o none
    Remove-Item $file
}
# Roll the one app onto a new image; nothing else. Changing an app also needs the right to join its environment,
# which no built-in role grants without much more besides.
Grant $deployPrincipal ServicePrincipal 'Contributor' $appId
$joinRole = 'Container Apps environment join'
if (-not (Find role definition list --name $joinRole --query '[0].id')) {
    $file = New-TemporaryFile
    @{ Name = $joinRole; Description = 'Deploy a container app into an existing environment.'
       Actions = @('Microsoft.App/managedEnvironments/join/action', 'Microsoft.App/managedEnvironments/read')
       AssignableScopes = @("/subscriptions/$(az account show --query id -o tsv)") } | ConvertTo-Json | Set-Content $file
    az role definition create --role-definition "@$file" -o none
    Remove-Item $file
}
Retry { Grant $deployPrincipal ServicePrincipal $joinRole $cae.id }

$account = Json (az account show --query '{tenant:tenantId, subscription:id}' -o json)
Write-Host "`nSet these repository variables so every push to main deploys (no secrets are involved):"
Write-Host "  gh variable set AZURE_CLIENT_ID --body $($deploy.appId) -R $GitHubRepository"
Write-Host "  gh variable set AZURE_TENANT_ID --body $($account.tenant) -R $GitHubRepository"
Write-Host "  gh variable set AZURE_SUBSCRIPTION_ID --body $($account.subscription) -R $GitHubRepository"
Write-Host "  gh variable set AZURE_RESOURCE_GROUP --body $ResourceGroup -R $GitHubRepository"
Write-Host "  gh variable set AZURE_CONTAINER_APP --body $App -R $GitHubRepository"
