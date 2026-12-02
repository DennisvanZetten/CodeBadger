param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$CertificatePath,

    [Parameter(Mandatory = $true)]
    [string]$CertificatePassword,

    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "win-x64"
)

$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must use three numeric parts, for example 1.2.3."
}

$versionParts = $Version.Split('.') | ForEach-Object { [int]$_ }
if ($versionParts[0] -lt 1) {
    throw "The MSIX major version must be at least 1."
}
if (@($versionParts | Where-Object { $_ -gt 65535 }).Count -gt 0) {
    throw "MSIX versions need a major version of at least 1 and each part must be no greater than 65535."
}

$projectDirectory = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $projectDirectory "CodeBadger.csproj"
Write-Host "[installer] Preparing bundled sandbox SDK..."
& (Join-Path $PSScriptRoot 'Build-SandboxSdk.ps1')
Write-Host "[installer] Sandbox SDK preparation complete."
$outputDirectory = Join-Path $projectDirectory "artifacts\installer\$Version"
$appPackagesDirectory = Join-Path $projectDirectory "artifacts\installer\.packages\$Version"
$appPackagesDirectoryRelative = "artifacts/installer/.packages/$Version/"
$importedSigningCertificate = $false
$trustedSigningCertificate = $false
$signingCertificateThumbprint = $null
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null

try {
    Write-Host "[installer] Loading signing certificate..."
    $certificateFile = (Resolve-Path -LiteralPath $CertificatePath).Path
    $signingCertificate = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile(
        $certificateFile,
        $CertificatePassword,
        [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)

    if ($signingCertificate.Subject -ne "CN=CodeBadger Local") {
        throw "The signing certificate subject must be CN=CodeBadger Local."
    }

    if (-not $signingCertificate.HasPrivateKey) {
        throw "The PFX does not contain a private signing key."
    }

    $signingCertificateThumbprint = $signingCertificate.Thumbprint
    $certificateStorePath = "Cert:\CurrentUser\My"
    $storedCertificate = Get-ChildItem -Path $certificateStorePath |
        Where-Object Thumbprint -eq $signingCertificateThumbprint |
        Select-Object -First 1
    if (-not $storedCertificate -or -not $storedCertificate.HasPrivateKey) {
        $securePassword = ConvertTo-SecureString -String $CertificatePassword -AsPlainText -Force
        try {
            $null = Import-PfxCertificate `
                -FilePath $certificateFile `
                -CertStoreLocation $certificateStorePath `
                -Password $securePassword `
                -ErrorAction Stop
        }
        finally {
            $securePassword.Dispose()
        }
        $importedSigningCertificate = $true
    }
    $storedCertificate = Get-ChildItem -Path $certificateStorePath |
        Where-Object Thumbprint -eq $signingCertificateThumbprint |
        Select-Object -First 1
    if (-not $storedCertificate -or -not $storedCertificate.HasPrivateKey) {
        throw "The signing certificate could not be imported into the current user's personal certificate store."
    }
    Write-Host "[installer] Signing certificate is available in CurrentUser\My."

    $repositoryCertificatePath = Join-Path $projectDirectory "Platforms\Windows\CodeBadger.cer"
    if (-not (Test-Path -LiteralPath $repositoryCertificatePath)) {
        throw "The public signing certificate is missing. Run installer/New-SigningCertificate.ps1 once and commit Platforms/Windows/CodeBadger.cer."
    }

    $repositoryCertificate = [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile($repositoryCertificatePath)
    if ($repositoryCertificate.Thumbprint -ne $signingCertificate.Thumbprint) {
        throw "The PFX signing key does not match Platforms/Windows/CodeBadger.cer."
    }
    $rootStorePath = "Cert:\CurrentUser\Root"
    $trustedCertificate = Get-ChildItem -Path $rootStorePath |
        Where-Object Thumbprint -eq $signingCertificateThumbprint |
        Select-Object -First 1
    if (-not $trustedCertificate) {
        Write-Host "[installer] Opening the current-user root certificate store..."
        $rootStore = [System.Security.Cryptography.X509Certificates.X509Store]::new(
            [System.Security.Cryptography.X509Certificates.StoreName]::Root,
            [System.Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser)
        try {
            $rootStore.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
            Write-Host "[installer] Checking the current-user root certificate store..."
            $rootCertificates = $rootStore.Certificates.Find(
                [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
                $signingCertificateThumbprint,
                $false)
            if ($rootCertificates.Count -eq 0) {
                Write-Host "[installer] Adding the CodeBadger certificate to the current-user root store..."
                $rootStore.Add($repositoryCertificate)
                $trustedSigningCertificate = $true
            }
        }
        finally {
            $rootStore.Close()
            $rootStore.Dispose()
        }
    }
    Write-Host "[installer] Signing certificate trust is ready."
    $packagePublisher = [xml](Get-Content -LiteralPath (Join-Path $projectDirectory "Platforms\Windows\Package.appxmanifest") -Raw)
    $packagePublisherName = $packagePublisher.Package.Identity.Publisher
    if ($packagePublisherName -ne $signingCertificate.Subject) {
        throw "Package.appxmanifest publisher '$packagePublisherName' does not match signing certificate subject '$($signingCertificate.Subject)'."
    }
    $repositoryCertificate.Dispose()

    $publishArguments = @(
        $projectFile,
        "--configuration", $Configuration,
        "--framework", "net10.0-windows10.0.19041.0",
        "--runtime", $RuntimeIdentifier,
        "-p:TargetFrameworks=net10.0-windows10.0.19041.0",
        "-p:RestoreSources=https://api.nuget.org/v3/index.json",
        "-p:WindowsPackageType=MSIX",
        "-p:AppxPackageSigningEnabled=true",
        "-p:AppxBundle=Never",
        "-p:AppxPackageDir=$appPackagesDirectoryRelative",
        "-p:AppxPackageSigningTimestampDigestAlgorithm=SHA256",
        "-p:AppxSymbolPackageEnabled=false",
        "-p:AppxPackageSigningTimestampServerUrl=http://timestamp.digicert.com",
        "-p:PackageCertificateThumbprint=$signingCertificateThumbprint",
        "-p:CodeBadgerSigningCertificateThumbprint=$($signingCertificate.Thumbprint)",
        "-p:Version=$Version",
        "-p:ApplicationDisplayVersion=$Version",
        "-p:ApplicationVersion=0",
        "-p:PackageLocation=$appPackagesDirectoryRelative"
    )

    Write-Host "[installer] Starting dotnet publish and MSIX signing for version $Version..."
    & dotnet publish @publishArguments --verbosity normal

    if ($LASTEXITCODE -ne 0) {
        throw "MSIX build failed (exit code $LASTEXITCODE)."
    }
    Write-Host "[installer] dotnet publish and MSIX signing completed."

    $packageDirectory = Join-Path $appPackagesDirectory "CodeBadger_${Version}.0_x64_Test"

    if (-not (Test-Path -LiteralPath $packageDirectory)) {
        throw "The generated MSIX package directory was not found under $appPackagesDirectory."
    }

    $generatedPackage = Get-ChildItem -Path $packageDirectory -Filter "*.msix" -File |
        Where-Object { $_.Name -notlike "Microsoft.WindowsAppRuntime.*" } |
        Select-Object -First 1

    if (-not $generatedPackage) {
        throw "The generated application MSIX was not found in $packageDirectory."
    }

    Write-Host "[installer] Validating MSIX signature..."
    $packageSignature = Get-AuthenticodeSignature -FilePath $generatedPackage.FullName
    if ($packageSignature.Status -notin @("Valid", "NotTrusted") -or
        -not $packageSignature.SignerCertificate -or
        $packageSignature.SignerCertificate.Thumbprint -ne $signingCertificate.Thumbprint) {
        $actualThumbprint = if ($packageSignature.SignerCertificate) { $packageSignature.SignerCertificate.Thumbprint } else { "<none>" }
        $statusMessage = if ($packageSignature.StatusMessage) { $packageSignature.StatusMessage } else { "<no status message>" }
        throw "The generated MSIX signature failed validation. Status='$($packageSignature.Status)'; signer='$actualThumbprint'; expected='$($signingCertificate.Thumbprint)'; details='$statusMessage'."
    }
    Write-Host "[installer] MSIX signature validated."

    Copy-Item -LiteralPath $generatedPackage.FullName -Destination (Join-Path $outputDirectory "CodeBadger.msix") -Force
    [IO.File]::WriteAllBytes(
        (Join-Path $outputDirectory "CodeBadger.cer"),
        $signingCertificate.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($generatedPackage.FullName)
    try {
        $manifestEntry = $archive.Entries | Where-Object FullName -eq "AppxManifest.xml" | Select-Object -First 1
        if (-not $manifestEntry) {
            throw "The generated MSIX does not contain AppxManifest.xml."
        }
        $reader = [IO.StreamReader]::new($manifestEntry.Open())
        try {
            [xml]$packageManifest = $reader.ReadToEnd()
        }
        finally {
            $reader.Dispose()
        }
    }
    finally {
        $archive.Dispose()
    }

    $namespaces = [System.Xml.XmlNamespaceManager]::new($packageManifest.NameTable)
    $namespaces.AddNamespace("f", "http://schemas.microsoft.com/appx/manifest/foundation/windows10")
    $dependencyNode = $packageManifest.SelectSingleNode("/f:Package/f:Dependencies/f:PackageDependency", $namespaces)
    if (-not $dependencyNode) {
        throw "The generated MSIX does not declare a Windows App Runtime package dependency."
    }
    $dependencyName = $dependencyNode.GetAttribute("Name")
    if ([string]::IsNullOrWhiteSpace($dependencyName)) {
        throw "The generated MSIX does not declare a Windows App Runtime package dependency."
    }

    $dependencyPath = Join-Path $packageDirectory "Dependencies\x64\$dependencyName.msix"
    if (-not (Test-Path -LiteralPath $dependencyPath)) {
        throw "The Windows App Runtime x64 dependency was not found at $dependencyPath."
    }

    $dependencySignature = Get-AuthenticodeSignature -FilePath $dependencyPath
    if ($dependencySignature.Status -ne "Valid" -or $dependencySignature.SignerCertificate.Subject -ne "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US") {
        throw "The Windows App Runtime dependency signature could not be verified."
    }

    $runtimePackage = [System.IO.Compression.ZipFile]::OpenRead($dependencyPath)
    try {
        $runtimeManifestEntry = $runtimePackage.Entries | Where-Object FullName -eq "AppxManifest.xml" | Select-Object -First 1
        if (-not $runtimeManifestEntry) {
            throw "The Windows App Runtime dependency does not contain AppxManifest.xml."
        }
        $runtimeReader = [IO.StreamReader]::new($runtimeManifestEntry.Open())
        try {
            [xml]$runtimeManifest = $runtimeReader.ReadToEnd()
        }
        finally {
            $runtimeReader.Dispose()
        }
    }
    finally {
        $runtimePackage.Dispose()
    }

    $runtimeIdentity = $runtimeManifest.Package.Identity
    if ($runtimeIdentity.Name -ne $dependencyName -or
        $runtimeIdentity.ProcessorArchitecture -ne "x64" -or
        [version]$runtimeIdentity.Version -lt [version]$dependencyNode.GetAttribute("MinVersion")) {
        throw "The packaged Windows App Runtime dependency does not satisfy the package manifest dependency."
    }

    New-Item -ItemType Directory -Path (Join-Path $outputDirectory "Dependencies\x64") -Force | Out-Null
    $dependencyAsset = Join-Path $outputDirectory "CodeBadger-WindowsAppRuntime-x64.msix"
    Copy-Item -LiteralPath $dependencyPath -Destination (Join-Path $outputDirectory "Dependencies\x64\$dependencyName.msix") -Force
    Copy-Item -LiteralPath $dependencyPath -Destination $dependencyAsset -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Install-Installer.ps1") -Destination $outputDirectory -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Install-CodeBadger.ps1") -Destination $outputDirectory -Force

    Write-Host "Signed CodeBadger $Version installer created in: $outputDirectory" -ForegroundColor Green
}
finally {
    Write-Host "[installer] Cleaning up temporary certificate-store entries..."
    if ($trustedSigningCertificate -and $signingCertificateThumbprint) {
        $rootStore = [System.Security.Cryptography.X509Certificates.X509Store]::new(
            [System.Security.Cryptography.X509Certificates.StoreName]::Root,
            [System.Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser)
        try {
            $rootStore.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
            $rootCertificates = $rootStore.Certificates.Find(
                [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
                $signingCertificateThumbprint,
                $false)
            foreach ($rootCertificate in $rootCertificates) {
                $rootStore.Remove($rootCertificate)
                $rootCertificate.Dispose()
            }
        }
        catch {
            Write-Warning "Could not remove the temporary CodeBadger root certificate: $($_.Exception.Message)"
        }
        finally {
            if ($rootStore) {
                $rootStore.Close()
                $rootStore.Dispose()
            }
        }
    }
    if ($importedSigningCertificate -and $signingCertificateThumbprint) {
        Get-ChildItem -Path "Cert:\CurrentUser\My" |
            Where-Object Thumbprint -eq $signingCertificateThumbprint |
            Remove-Item -Force -ErrorAction SilentlyContinue
    }
    if ($repositoryCertificate) {
        $repositoryCertificate.Dispose()
    }
    if ($signingCertificate) {
        $signingCertificate.Dispose()
    }
}
