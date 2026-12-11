[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $PayloadMapPath,

    [Parameter(Mandatory = $true)]
    [string] $CatalogRoot,

    [Parameter(Mandatory = $true)]
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $ActiveRuntimeIdentifier,

    [Parameter(Mandatory = $true)]
    [string] $OutputCsvPath,

    [Parameter(Mandatory = $true)]
    [string] $SourceBaseDirectory,

    [Parameter(Mandatory = $true)]
    [string] $WebView2ResolvedAssetsFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-NormalizedPackagePath {
    param([Parameter(Mandatory = $true)][string] $Path)

    return $Path.Trim().Trim('"').Replace('/', '\').TrimStart('\')
}

function Resolve-PayloadSourcePath {
    param(
        [Parameter(Mandatory = $true)][string] $Path,
        [Parameter(Mandatory = $true)][string] $BaseDirectory
    )

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }

    return [System.IO.Path]::GetFullPath((Join-Path $BaseDirectory $Path))
}

function Resolve-WebView2ManagedDependency {
    param(
        [Parameter(Mandatory = $true)][string] $AssetsFilePath,
        [Parameter(Mandatory = $true)][string] $RuntimeIdentifier
    )

    if (-not (Test-Path -LiteralPath $AssetsFilePath -PathType Leaf)) {
        throw "Resolved WebView2 dependency assets are missing for '$RuntimeIdentifier': '$AssetsFilePath'."
    }

    $assets = Get-Content -LiteralPath $AssetsFilePath -Raw | ConvertFrom-Json -AsHashtable
    $matchingTargets = @($assets.targets.Keys | Where-Object { $_.EndsWith("/$RuntimeIdentifier", [System.StringComparison]::OrdinalIgnoreCase) })
    if ($matchingTargets.Count -ne 1) {
        throw "Expected one resolved dependency target for '$RuntimeIdentifier' in '$AssetsFilePath'; found $($matchingTargets.Count)."
    }

    $webView2Dependencies = @($assets.targets[$matchingTargets[0]].Keys | Where-Object { $_ -match '^Microsoft\.Web\.WebView2/' })
    if ($webView2Dependencies.Count -ne 1) {
        throw "Expected one resolved Microsoft.Web.WebView2 dependency for '$RuntimeIdentifier'; found $($webView2Dependencies.Count)."
    }

    $library = $assets.libraries[$webView2Dependencies[0]]
    if ($null -eq $library -or [string]::IsNullOrWhiteSpace([string]$library.path)) {
        throw "The resolved Microsoft.Web.WebView2 package path is missing for '$RuntimeIdentifier'."
    }

    foreach ($packageFolder in $assets.packageFolders.Keys) {
        $packageRoot = [System.IO.Path]::GetFullPath((Join-Path $packageFolder $library.path))
        $managedAssembly = Join-Path $packageRoot 'lib_manual\netcoreapp3.0\Microsoft.Web.WebView2.Core.dll'
        if (-not (Test-Path -LiteralPath $managedAssembly -PathType Leaf)) {
            continue
        }

        try {
            $identity = [System.Reflection.AssemblyName]::GetAssemblyName($managedAssembly)
        }
        catch {
            throw "The resolved managed WebView2 dependency is not a managed assembly for '$RuntimeIdentifier': '$managedAssembly'."
        }

        if (-not $identity.Name.Equals('Microsoft.Web.WebView2.Core', [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "The resolved WebView2 dependency has unexpected assembly identity '$($identity.FullName)' for '$RuntimeIdentifier'."
        }

        return [pscustomobject]@{
            Path = [System.IO.Path]::GetFullPath($managedAssembly)
            Identity = $identity.FullName
            SHA256 = (Get-FileHash -LiteralPath $managedAssembly -Algorithm SHA256).Hash
            Package = $webView2Dependencies[0]
        }
    }

    throw "The managed Microsoft.Web.WebView2.Core.dll asset was not found in the resolved package folders for '$RuntimeIdentifier'."
}

try {
    if (-not (Test-Path -LiteralPath $PayloadMapPath -PathType Leaf)) {
        throw "The effective WAP payload map was not produced: '$PayloadMapPath'."
    }

    $catalogInventories = @{}
    foreach ($runtimeIdentifier in @('win-x64', 'win-arm64')) {
        $catalogDirectory = Join-Path (Join-Path $CatalogRoot $runtimeIdentifier) 'publish'
        if (-not (Test-Path -LiteralPath $catalogDirectory -PathType Container)) {
            throw "Required published catalog is missing for '$runtimeIdentifier': '$catalogDirectory'."
        }

        $inventory = [System.Collections.Generic.Dictionary[string, object]]::new([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($file in Get-ChildItem -LiteralPath $catalogDirectory -File -Recurse) {
            $relativePath = [System.IO.Path]::GetRelativePath($catalogDirectory, $file.FullName).Replace('/', '\')
            if ($relativePath.Split('\') -contains 'RestApi' -or $file.Extension -ieq '.pri') {
                throw "The verified '$runtimeIdentifier' catalog contains an unexpected nested RestApi or PRI file: '$relativePath'."
            }

            $inventory.Add($relativePath, [pscustomobject]@{
                RelativePath = $relativePath
                FullPath = [System.IO.Path]::GetFullPath($file.FullName)
                SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            })
        }

        if ($inventory.Count -eq 0) {
            throw "Required published catalog is empty for '$runtimeIdentifier': '$catalogDirectory'."
        }

        foreach ($requiredName in @(
                'PS7ScriptDesk.RestApiProofHost.exe',
                'PS7ScriptDesk.RestApiProofHost.deps.json',
                'PS7ScriptDesk.RestApiProofHost.runtimeconfig.json')) {
            if (-not $inventory.ContainsKey($requiredName)) {
                throw "Required host executable or runtime manifest '$requiredName' is missing from '$runtimeIdentifier'."
            }
        }

        $catalogInventories[$runtimeIdentifier] = [pscustomobject]@{
            Root = [System.IO.Path]::GetFullPath($catalogDirectory)
            Files = $inventory
        }
    }

    $errors = [System.Collections.Generic.List[string]]::new()
    $destinations = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $mappedCatalogFiles = @{
        'win-x64' = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        'win-arm64' = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    }
    $csvRows = [System.Collections.Generic.List[object]]::new()
    $mapRows = 0
    $rootWebView2Mappings = [System.Collections.Generic.List[object]]::new()
    $resolvedWebView2 = Resolve-WebView2ManagedDependency $WebView2ResolvedAssetsFile $ActiveRuntimeIdentifier

    foreach ($line in Get-Content -LiteralPath $PayloadMapPath) {
        if ([string]::IsNullOrWhiteSpace($line)) {
            continue
        }

        $separator = $line.IndexOf('|')
        if ($separator -lt 1 -or $separator -eq ($line.Length - 1)) {
            $errors.Add("Malformed effective payload map row $($mapRows + 1).")
            continue
        }

        $mapRows++
        $sourceText = $line.Substring(0, $separator).Trim().Trim('"')
        $destination = ConvertTo-NormalizedPackagePath $line.Substring($separator + 1)
        if (-not $destinations.Add($destination)) {
            $errors.Add("Duplicate package destination (Windows case-insensitive comparison): '$destination'.")
        }

        $source = Resolve-PayloadSourcePath $sourceText $SourceBaseDirectory
        $sourceExists = Test-Path -LiteralPath $source -PathType Leaf
        if (-not $sourceExists) {
            $errors.Add("Mapped package source does not exist: '$source' (destination '$destination').")
        }

        if ([System.IO.Path]::GetFileName($destination) -ieq 'Microsoft.Web.WebView2.Core.dll' -and
            -not $destination.StartsWith('RestApi\', [System.StringComparison]::OrdinalIgnoreCase)) {
            $rootWebView2Mappings.Add([pscustomobject]@{ Source = $source; Exists = $sourceExists; Destination = $destination })
            if ($source -match '(?i)(?:^|[\\/])native_uap(?:[\\/]|$)') {
                $errors.Add("The root WebView2 Core mapping cannot use a native_uap asset: '$source'.")
            }

            if ($sourceExists) {
                try {
                    $mappedIdentity = [System.Reflection.AssemblyName]::GetAssemblyName($source)
                    if (-not $mappedIdentity.FullName.Equals($resolvedWebView2.Identity, [System.StringComparison]::OrdinalIgnoreCase)) {
                        $errors.Add("The root WebView2 Core assembly identity does not match the resolved '$($resolvedWebView2.Package)' dependency for '$ActiveRuntimeIdentifier'.")
                    }
                    $mappedHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
                    if (-not $mappedHash.Equals($resolvedWebView2.SHA256, [System.StringComparison]::OrdinalIgnoreCase)) {
                        $errors.Add("The root WebView2 Core SHA256 does not match the resolved '$($resolvedWebView2.Package)' managed asset for '$ActiveRuntimeIdentifier'.")
                    }
                }
                catch [System.BadImageFormatException] {
                    $errors.Add("The root WebView2 Core mapping has no valid managed assembly metadata: '$source'.")
                }
                catch [System.IO.FileLoadException] {
                    $errors.Add("The root WebView2 Core mapping has no valid managed assembly metadata: '$source'.")
                }
                catch {
                    $errors.Add("The root WebView2 Core mapping has no valid managed assembly metadata: '$source'.")
                }
            }
        }

        if (-not $destination.StartsWith('RestApi\', [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        $runtimeIdentifier = $null
        $relativePath = $null
        if ($destination.StartsWith('RestApi\win-x64\', [System.StringComparison]::OrdinalIgnoreCase)) {
            $runtimeIdentifier = 'win-x64'
            $relativePath = $destination.Substring('RestApi\win-x64\'.Length)
        }
        elseif ($destination.StartsWith('RestApi\win-arm64\', [System.StringComparison]::OrdinalIgnoreCase)) {
            $runtimeIdentifier = 'win-arm64'
            $relativePath = $destination.Substring('RestApi\win-arm64\'.Length)
        }

        if ($null -eq $runtimeIdentifier -or [string]::IsNullOrWhiteSpace($relativePath)) {
            $errors.Add("Unexpected REST API package destination: '$destination'.")
            continue
        }

        if ([System.IO.Path]::GetExtension($destination) -ieq '.pri') {
            $errors.Add("PRI resource files are forbidden under RestApi: '$destination'.")
        }

        $inventory = $catalogInventories[$runtimeIdentifier].Files
        if (-not $inventory.ContainsKey($relativePath)) {
            $errors.Add("Unexpected file under '$runtimeIdentifier' REST API destination: '$destination'.")
            $actualHash = if ($sourceExists) { (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash } else { '' }
            $csvRows.Add([pscustomobject]@{
                RuntimeIdentifier = $runtimeIdentifier
                Destination = $destination
                MappedSource = $source
                ExpectedSource = ''
                MappedSourceExists = $sourceExists
                ActualSHA256 = $actualHash
                ExpectedSHA256 = ''
                HashMatch = $false
            })
            continue
        }

        $expected = $inventory[$relativePath]
        $mappedCatalogFiles[$runtimeIdentifier].Add($relativePath) | Out-Null
        $actualHash = if ($sourceExists) { (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash } else { '' }
        $hashMatch = $sourceExists -and $actualHash.Equals($expected.SHA256, [System.StringComparison]::OrdinalIgnoreCase)
        if (-not $hashMatch) {
            $errors.Add("Mapped source hash does not match the verified '$runtimeIdentifier' catalog for '$relativePath'.")
        }

        $csvRows.Add([pscustomobject]@{
            RuntimeIdentifier = $runtimeIdentifier
            Destination = $destination
            MappedSource = $source
            ExpectedSource = $expected.FullPath
            MappedSourceExists = $sourceExists
            ActualSHA256 = $actualHash
            ExpectedSHA256 = $expected.SHA256
            HashMatch = $hashMatch
        })
    }

    if ($mapRows -eq 0) {
        $errors.Add('The effective package map contains no file mappings.')
    }

    if ($rootWebView2Mappings.Count -ne 1) {
        $errors.Add("Expected exactly one root Microsoft.Web.WebView2.Core.dll mapping for '$ActiveRuntimeIdentifier'; found $($rootWebView2Mappings.Count).")
    }

    foreach ($runtimeIdentifier in @('win-x64', 'win-arm64')) {
        $expectedFiles = $catalogInventories[$runtimeIdentifier].Files
        foreach ($relativePath in $expectedFiles.Keys) {
            if (-not $mappedCatalogFiles[$runtimeIdentifier].Contains($relativePath)) {
                $errors.Add("Missing required '$runtimeIdentifier' REST API mapping: 'RestApi\$runtimeIdentifier\$relativePath'.")
            }
        }
    }

    if ($mappedCatalogFiles[$ActiveRuntimeIdentifier].Count -eq 0) {
        $errors.Add("The active WAP architecture '$ActiveRuntimeIdentifier' has no REST API catalog mappings.")
    }

    $outputDirectory = Split-Path -Parent $OutputCsvPath
    if (-not (Test-Path -LiteralPath $outputDirectory -PathType Container)) {
        New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    }

    $csvHeader = 'RuntimeIdentifier,Destination,MappedSource,ExpectedSource,MappedSourceExists,ActualSHA256,ExpectedSHA256,HashMatch'
    $csvText = if ($csvRows.Count -gt 0) {
        ($csvRows | ConvertTo-Csv -NoTypeInformation) -join [Environment]::NewLine
    }
    else {
        $csvHeader
    }
    [System.IO.File]::WriteAllText($OutputCsvPath, $csvText + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))

    if ($errors.Count -gt 0) {
        throw (($errors | Select-Object -Unique) -join [Environment]::NewLine)
    }

    Write-Host "Validated $($mappedCatalogFiles['win-x64'].Count) win-x64 and $($mappedCatalogFiles['win-arm64'].Count) win-arm64 catalog files across $mapRows effective package mappings."
    Write-Host "Validated managed WebView2 Core for '$ActiveRuntimeIdentifier' against resolved dependency '$($resolvedWebView2.Package)' (SHA256 $($resolvedWebView2.SHA256))."
    Write-Host "Mapping evidence: $OutputCsvPath"
}
catch {
    [Console]::Error.WriteLine("REST API MSIX package integrity validation failed: $($_.Exception.Message)")
    exit 1
}
