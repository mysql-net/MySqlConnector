# Signs the assemblies in the NuGet packages in the specified directory (e.g., created by 'dotnet pack') with Azure Artifact Signing.
param(
	[Parameter(Mandatory)] [string] $PackagesPath,
	[Parameter(Mandatory)] [string] $Endpoint,
	[Parameter(Mandatory)] [string] $Account,
	[Parameter(Mandatory)] [string] $CertificateProfile
)

$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$toolPath = Join-Path $repoRoot 'artifacts\sign-tool'
$extractedPath = Join-Path $repoRoot "artifacts\sign-packages\$([guid]::NewGuid().ToString('N'))"
$packages = @(Get-ChildItem -LiteralPath $PackagesPath -Filter '*.nupkg' -File)

# https://github.com/dotnet/sign only has prerelease versions
& dotnet tool install --tool-path $toolPath sign --version 0.9.1-beta.26622.4
if ($LASTEXITCODE -ne 0)
{
	throw "dotnet tool install failed with exit code $LASTEXITCODE"
}

# 'sign' would also sign a package that it was given, so extract the packages and sign the assemblies by themselves
foreach ($package in $packages)
{
	[System.IO.Compression.ZipFile]::ExtractToDirectory($package.FullName, (Join-Path $extractedPath $package.BaseName))
}

& (Join-Path $toolPath 'sign') code artifact-signing `
	--artifact-signing-endpoint $Endpoint `
	--artifact-signing-account $Account `
	--artifact-signing-certificate-profile $CertificateProfile `
	--azure-credential-type azure-cli `
	--description MySqlConnector `
	--description-url https://mysqlconnector.net/ `
	--base-directory $extractedPath `
	--verbosity information `
	'**/*.dll'
if ($LASTEXITCODE -ne 0)
{
	throw "sign failed with exit code $LASTEXITCODE"
}

foreach ($package in $packages)
{
	Remove-Item -LiteralPath $package.FullName
	[System.IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $extractedPath $package.BaseName), $package.FullName)
	Write-Output "Signed the assemblies in $($package.Name)"
}
