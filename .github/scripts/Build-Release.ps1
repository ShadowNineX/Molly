#Requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $Tag,
    [Parameter(Mandatory)] [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
if ($Tag -cnotmatch '\Av(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z') {
    throw 'Use a stable version tag in vMAJOR.MINOR.PATCH form.'
}
$releaseVersion = $Tag.Substring(1)
$fileVersion = [version]($releaseVersion + '.0')
if ($fileVersion.Major -gt 65535 -or $fileVersion.Minor -gt 65535 -or $fileVersion.Build -gt 65535) {
    throw 'Each Windows file version component must fit in an unsigned 16-bit integer.'
}

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $repository 'src/Molly/Molly.csproj'
$output = [IO.Path]::GetFullPath($OutputPath)
if ([IO.Path]::GetFileName($output) -cne 'Molly-win-x64.exe') {
    throw 'The output file name must be Molly-win-x64.exe.'
}
$null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $output)

$temporary = [IO.Directory]::CreateTempSubdirectory('Molly-release-')
try {
    $publishArguments = @(
        'publish', $project, '-c', 'Release', '-r', 'win-x64', '-p:Platform=x64',
        '-p:MollyPortableRelease=true', "-p:Version=$releaseVersion", '-o', $temporary.FullName
    )
    dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'The portable Molly publish failed.' }

    $exe = Join-Path $temporary.FullName 'Molly.exe'
    $payload = @(Get-ChildItem -LiteralPath $temporary.FullName -Recurse -File |
        Where-Object Extension -NE '.pdb')
    if ($payload.Count -ne 1 -or $payload[0].FullName -cne $exe) {
        $relativePaths = $payload | ForEach-Object { [IO.Path]::GetRelativePath($temporary.FullName, $_.FullName) }
        throw "The portable release must be a single executable. Publish output: $($relativePaths -join ', ')."
    }

    $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    if ([version]$versionInfo.FileVersion -ne $fileVersion -or
        ($versionInfo.ProductVersion -split '\+', 2)[0] -cne $releaseVersion) {
        throw "Molly.exe does not report release version $releaseVersion."
    }
    if (Test-Path -LiteralPath (Join-Path $repository '.git')) {
        $commit = git -C $repository rev-parse HEAD
        if ($LASTEXITCODE -ne 0 -or $versionInfo.ProductVersion -cne "$releaseVersion+$commit") {
            throw 'Molly.exe does not identify the checked-out Git commit.'
        }
    }

    $stream = [IO.File]::OpenRead($exe)
    try {
        $reader = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($reader.PEHeaders.CoffHeader.Machine -ne [Reflection.PortableExecutable.Machine]::Amd64) {
                throw 'Molly.exe is not an x64 executable.'
            }
        } finally {
            $reader.Dispose()
        }
    } finally {
        $stream.Dispose()
    }

    Copy-Item -LiteralPath $exe -Destination $output
} finally {
    $temporary.Delete($true)
}

$sha256 = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Output "Built Molly $Tag (x64), SHA-256 $sha256"
if ($env:GITHUB_OUTPUT) {
    "sha256=$sha256" >> $env:GITHUB_OUTPUT
}
