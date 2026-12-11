#Requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $Tag,
    [Parameter(Mandatory)] [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
if ($Tag -cnotmatch '\Av(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z') {
    throw 'Use a stable version tag in vMAJOR.MINOR.PATCH form.'
}
$version = [version]($Tag.Substring(1) + '.0')
if ($version.Major -gt 65535 -or $version.Minor -gt 65535 -or $version.Build -gt 65535) {
    throw 'Each MSIX version component must fit in an unsigned 16-bit integer.'
}

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $repository 'src/Molly/Molly.csproj'
$sourceManifest = Join-Path $repository 'src/Molly/Package.appxmanifest'
$output = [IO.Path]::GetFullPath($OutputPath)
$null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output)

[xml] $projectXml = Get-Content -LiteralPath $project -Raw
$packages = $projectXml.Project.ItemGroup.PackageReference
$winappVersion = ($packages | Where-Object Include -eq 'Microsoft.Windows.SDK.BuildTools.WinApp').Version
$sdkVersion = ($packages | Where-Object Include -eq 'Microsoft.Windows.SDK.BuildTools').Version
$nuget = $env:NUGET_PACKAGES
if (-not $nuget) {
    $nuget = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages'
}
$winapp = Join-Path $nuget "microsoft.windows.sdk.buildtools.winapp/$winappVersion/tools/win-x64/winapp.exe"
if (-not (Test-Path -LiteralPath $winapp -PathType Leaf)) {
    throw 'Restore Molly.slnx with the .NET 11 SDK before running this script.'
}

$pfxBase64 = $env:MOLLY_SIGNING_PFX_BASE64
$pfxPassword = $env:MOLLY_SIGNING_PFX_PASSWORD
$env:MOLLY_SIGNING_PFX_BASE64 = $null
$env:MOLLY_SIGNING_PFX_PASSWORD = $null
$publisher = $env:MOLLY_RELEASE_PUBLISHER
$sign = [bool]($pfxBase64 -or $pfxPassword)
if ($sign -and (-not $pfxBase64 -or -not $pfxPassword -or -not $publisher)) {
    throw 'Signed releases require MOLLY_SIGNING_PFX_BASE64, MOLLY_SIGNING_PFX_PASSWORD, and MOLLY_RELEASE_PUBLISHER.'
}

$temporary = [IO.Directory]::CreateTempSubdirectory('Molly-release-')
$manifestPath = Join-Path $temporary.FullName 'AppxManifest.xml'
$certificates = @()
$store = $null
$installedSigner = $null
try {
    [xml] $manifest = Get-Content -LiteralPath $sourceManifest -Raw
    $manifest.Package.Identity.Version = $version.ToString(4)
    if ($sign) {
        $manifest.Package.Identity.Publisher = $publisher
    }
    $manifest.Save($manifestPath)

    $packageArguments = @(
        'package', $project, '-c', 'Release', '--arch', 'x64', '--self-contained',
        '--property', 'SelfContained=true', '--property', "MollyReleaseManifest=$manifestPath",
        '--no-sign', '--output', $output
    )
    & $winapp @packageArguments
    if ($LASTEXITCODE -ne 0) { throw 'WinApp could not build the release MSIX.' }

    $archive = [IO.Compression.ZipFile]::OpenRead($output)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('AppxManifest.xml').Open())
        try { [xml] $result = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $identity = $result.Package.Identity
        if ($identity.Version -ne $version.ToString(4) -or $identity.ProcessorArchitecture -ne 'x64' -or
            $identity.Name -cne $manifest.Package.Identity.Name -or
            $identity.Publisher -cne $manifest.Package.Identity.Publisher -or
            -not $archive.GetEntry('Molly.exe') -or -not $archive.GetEntry('coreclr.dll')) {
            throw 'The packaged identity or runtime does not match the requested self-contained x64 release.'
        }
    } finally {
        $archive.Dispose()
    }

    if ($sign) {
        $pfx = [Convert]::FromBase64String($pfxBase64)
        try {
            $certificates = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12Collection(
                $pfx, $pfxPassword, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::UserKeySet, $null)
        } finally {
            [Array]::Clear($pfx)
        }
        $signers = @($certificates | Where-Object { $_.HasPrivateKey -and $_.Subject -ceq $publisher })
        if ($signers.Count -ne 1) { throw 'The signing certificate must match MOLLY_RELEASE_PUBLISHER.' }
        $signer = $signers[0]
        $store = [Security.Cryptography.X509Certificates.X509Store]::new('My', 'CurrentUser')
        $store.Open('ReadWrite')
        if ($store.Certificates.Find('FindByThumbprint', $signer.Thumbprint, $false).Count -ne 0) {
            throw 'The release runner already has this signing certificate in its personal store.'
        }
        $store.Add($signer)
        $installedSigner = $signer

        $signTool = Get-ChildItem (Join-Path $nuget "microsoft.windows.sdk.buildtools/$sdkVersion/bin") -Filter signtool.exe -Recurse |
            Where-Object DirectoryName -Like '*\x64' | Select-Object -First 1
        if (-not $signTool) { throw 'The restored Windows SDK does not contain x64 SignTool.' }
        & $signTool.FullName sign /sha1 $signer.Thumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 $output
        if ($LASTEXITCODE -ne 0) { throw 'SignTool could not sign the release MSIX.' }
        & $signTool.FullName verify /pa /all $output
        if ($LASTEXITCODE -ne 0) { throw 'Windows did not verify the MSIX release signature.' }
    }
} finally {
    if ($installedSigner) { $store.Remove($installedSigner) }
    if ($store) { $store.Dispose() }
    foreach ($certificate in $certificates) {
        $certificate.Dispose()
    }
    [IO.File]::Delete($manifestPath)
    $temporary.Delete()
}

$sha256 = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Output "Built Molly $Tag (x64), SHA-256 $sha256"
if ($env:GITHUB_OUTPUT) {
    "signed=$($sign.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
    "sha256=$sha256" >> $env:GITHUB_OUTPUT
}
