[CmdletBinding()]
param(
    [string[]]$Source,
    [ValidateSet('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64')]
    [string[]]$Runtime = @('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64'),
    # Publishes every runtime concurrently. Faster, but the runtimes share NuGet assets state; keep it off
    # when another build of this repository may run at the same time.
    [switch]$Parallel,
    # Skips the MultiPlatforms ZIP. Local iteration only needs the executables.
    [switch]$SkipZip,
    # Skips the self-contained Android APK. The APK is a GitHub release asset and is not included in the ZIP.
    [switch]$SkipAndroid,
    # Writes the MultiPlatforms ZIP with the fastest level. Release downloads get bigger, the build gets faster.
    [switch]$FastZip,
    # Skips single-file compression. Bigger executables; measured slower when runtimes publish concurrently.
    [switch]$NoSingleFileCompression
)

$ErrorActionPreference = 'Stop'
$scriptStarted = [Diagnostics.Stopwatch]::StartNew()
$publishDirectory = Join-Path $PSScriptRoot 'publish'
$sourceDirectory = Join-Path $PSScriptRoot 'src'
$artifactsDirectory = Join-Path $sourceDirectory 'SharpFAI.Editor/obj/single-file-publish'
$editorProject = Join-Path $sourceDirectory 'SharpFAI.Editor/SharpFAI.Editor.csproj'
$androidProject = Join-Path $sourceDirectory 'SharpFAI.Editor.Android/SharpFAI.Editor.Android.csproj'
$androidRuntime = 'android-arm64'
$androidAbi = 'arm64-v8a'
$androidStagedApk = Join-Path $sourceDirectory "SharpFAI.Editor.Android/bin/Release/net11.0-android/$androidRuntime/cn.starray.sharpfai-Signed.apk"
$modNames = @('SharpFAI.Mcp', 'SharpFAI.RainbowUi', 'SharpFAI.WebMirror')
$projectProperties = @(
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    "-p:EnableCompressionInSingleFile=$(-not $NoSingleFileCompression)",
    '-p:PublishTrimmed=false',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-p:GeneratePackageOnBuild=false',
    '-p:EnableSingleFileAnalyzer=false',
    '-p:UseArtifactsOutput=true',
    "-p:ArtifactsPath=$artifactsDirectory"
)
$concurrent = $Parallel -and $Runtime.Count -gt 1
$processWindowOptions = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{ NoNewWindow = $true } }
$publishArguments = @('--configuration', 'Release', '--self-contained', 'true', '--nologo', '--no-restore') +
    $projectProperties
if ($concurrent) {
    # Four concurrent publishes each spinning up a full MSBuild node graph oversubscribes the CPU,
    # which measured slower than fewer nodes per process. Split the core budget across the runtimes.
    $publishArguments += @(
        '-nodeReuse:false',
        "-maxcpucount:$([Math]::Max(1, [int][Math]::Floor([Environment]::ProcessorCount / $Runtime.Count)))"
    )
}

$version = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props') -Raw)).Project.PropertyGroup |
    ForEach-Object { $_.VersionPrefix } |
    Where-Object { $_ } |
    Select-Object -First 1
if (-not $version) {
    throw 'Directory.Build.props does not define VersionPrefix.'
}

function Get-EditorFileName([string]$runtime) {
    $fileName = "SharpFAI.Editor-$runtime-$version"
    if ($runtime -eq 'win-x64') {
        return "$fileName.exe"
    }
    return $fileName
}

function Get-AndroidFileName {
    return "SharpFAI.Editor-$androidRuntime-$version.apk"
}

function Restore-AndroidPackage {
    # The Android graph also contains the editor projects. Restore it before the RID-complete desktop
    # restore so the desktop publishes retain the assets they need for --no-restore.
    $arguments = @('restore', $androidProject, '--nologo')
    foreach ($packageSource in $Source) {
        $arguments += @('--source', $packageSource)
    }
    & dotnet @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed for the Android package (exit code $LASTEXITCODE)."
    }
}

function Restore-PublishInputs {
    # One restore covering every runtime keeps project.assets.json complete, so the concurrent
    # publishes below can run with --no-restore and never race on the same assets file.
    $previous = $env:RuntimeIdentifiers
    $env:RuntimeIdentifiers = $Runtime -join ';'
    try {
        $restoreArguments = @('restore', $editorProject, '--nologo',
            '-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$artifactsDirectory")
        foreach ($packageSource in $Source) {
            $restoreArguments += @('--source', $packageSource)
        }
        & dotnet @restoreArguments | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet restore failed (exit code $LASTEXITCODE)."
        }
    } finally {
        $env:RuntimeIdentifiers = $previous
    }
}

function Start-Publish([string]$project, [string]$name, [string]$runtime, [string]$logDirectory) {
    $bundleRoot = [IO.Path]::GetFullPath((Join-Path $artifactsDirectory 'bundle')) + [IO.Path]::DirectorySeparatorChar
    $bundleDirectory = [IO.Path]::GetFullPath((Join-Path $bundleRoot "$runtime/$name"))
    if (-not $bundleDirectory.StartsWith($bundleRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Publish output must remain inside $bundleRoot."
    }
    if (Test-Path -LiteralPath $bundleDirectory) {
        Remove-Item -LiteralPath $bundleDirectory -Recurse -Force
    }

    $arguments = @('publish', $project, '--runtime', $runtime, '--output', $bundleDirectory) + $publishArguments

    $log = Join-Path $logDirectory "$runtime-$name.log"
    Write-Host "Publishing $name ($runtime)…"
    $process = Start-Process -FilePath 'dotnet' -ArgumentList (ConvertTo-ArgumentString $arguments) `
        @processWindowOptions -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    return [pscustomobject]@{
        Process = $process
        Runtime = $runtime
        Log = $log
        BundleDirectory = $bundleDirectory
        ExecutableName = if ($runtime -eq 'win-x64') { "$name.exe" } else { $name }
    }
}

function ConvertTo-ArgumentString([string[]]$arguments) {
    return ($arguments | ForEach-Object {
        if ($_ -match '\s') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    }) -join ' '
}

function Complete-Publish($publish) {
    $publish.Process.WaitForExit()
    $exitCode = $publish.Process.ExitCode
    if ($exitCode -ne 0) {
        if (Test-Path -LiteralPath $publish.Log) {
            Get-Content -LiteralPath $publish.Log -Tail 40 | Out-Host
        }
        if (Test-Path -LiteralPath "$($publish.Log).err") {
            Get-Content -LiteralPath "$($publish.Log).err" -Tail 40 | Out-Host
        }
        throw "dotnet publish failed for $($publish.Runtime) (exit code $exitCode, log $($publish.Log))."
    }

    $stagedExe = Join-Path $publish.BundleDirectory $publish.ExecutableName
    if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) {
        throw "dotnet publish did not produce $stagedExe."
    }
    return $stagedExe
}

function Move-PublishedFile([string]$stagedExe, [string]$fileName, [string]$runtime) {
    $publishedExe = Join-Path $publishDirectory $fileName
    try {
        [IO.File]::Move($stagedExe, $publishedExe, $true)
    } catch {
        throw "Could not replace $publishedExe. Close the running application and try again. $($_.Exception.Message)"
    }

    Write-Host "Published $publishedExe"
    if ($runtime -eq 'win-x64') {
        $latestExe = Join-Path $publishDirectory "SharpFAI.Editor-$runtime-latest.exe"
        Copy-Item -LiteralPath $publishedExe -Destination $latestExe -Force
        Write-Host "Copied $latestExe"
    }
    return [pscustomobject]@{
        Path = $publishedExe
        FileName = $fileName
        Runtime = $runtime
    }
}

function Publish-AndroidPackage([string]$logDirectory) {
    $log = Join-Path $logDirectory "$androidRuntime-android.log"
    $arguments = @(
        'build',
        $androidProject,
        '--configuration', 'Release',
        '--nologo',
        '--no-restore',
        '-p:EmbedAssembliesIntoApk=true',
        '-p:DebugType=none',
        '-p:DebugSymbols=false'
    )

    Write-Host "Publishing Android APK ($androidRuntime)…"
    $process = Start-Process -FilePath 'dotnet' -ArgumentList (ConvertTo-ArgumentString $arguments) `
        @processWindowOptions -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) {
        if (Test-Path -LiteralPath $log) {
            Get-Content -LiteralPath $log -Tail 60 | Out-Host
        }
        if (Test-Path -LiteralPath "$log.err") {
            Get-Content -LiteralPath "$log.err" -Tail 60 | Out-Host
        }
        throw "dotnet build failed for the Android package (exit code $($process.ExitCode), log $log)."
    }

    if (-not (Test-Path -LiteralPath $androidStagedApk -PathType Leaf)) {
        throw "dotnet build did not produce the Android APK: $androidStagedApk"
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $apk = [IO.Compression.ZipFile]::OpenRead($androidStagedApk)
    try {
        $assemblyStore = "lib/$androidAbi/libassembly-store.so"
        if (-not ($apk.Entries | Where-Object FullName -ceq $assemblyStore)) {
            throw "The Android APK is not self-contained: it does not contain $assemblyStore."
        }
    } finally {
        $apk.Dispose()
    }

    $fileName = Get-AndroidFileName
    $publishedApk = Join-Path $publishDirectory $fileName
    Copy-Item -LiteralPath $androidStagedApk -Destination $publishedApk -Force
    Write-Host "Published $publishedApk"
}

function Restore-ModPackages {
    # Runs before the runtime restore: this graph also includes the editor project, and its restore
    # must not overwrite the RID-complete assets the parallel publishes rely on.
    $modArtifacts = Join-Path $artifactsDirectory 'mods'
    foreach ($name in $modNames) {
        $project = Join-Path $sourceDirectory "mods/$name/$name.csproj"
        $arguments = @('restore', $project, '--artifacts-path', $modArtifacts, '--nologo')
        foreach ($packageSource in $Source) {
            $arguments += @('--source', $packageSource)
        }
        & dotnet @arguments | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet restore failed for $name (exit code $LASTEXITCODE)."
        }
    }
}

function Publish-ModPackages {
    $modArtifacts = Join-Path $artifactsDirectory 'mods'
    $modOutput = Join-Path $publishDirectory 'Mods'
    New-Item -ItemType Directory -Path $modOutput -Force | Out-Null

    foreach ($name in $modNames) {
        $project = Join-Path $sourceDirectory "mods/$name/$name.csproj"
        $buildArguments = @('--configuration', 'Release', '--artifacts-path', $modArtifacts, '--nologo',
            '--no-restore', '-p:DebugType=none', '-p:DebugSymbols=false')
        & dotnet build $project @buildArguments | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet build failed for $name (exit code $LASTEXITCODE)."
        }

        $fileName = "$name.sharpfaimod"
        $stagedPackage = Join-Path $modArtifacts "bin/$name/release/$fileName"
        $publishedPackage = Join-Path $modOutput $fileName
        Copy-Item -LiteralPath $stagedPackage -Destination $publishedPackage -Force
        Write-Host "Published $publishedPackage"

        $stagedDirectory = Join-Path $modArtifacts "bin/$name/release/package/$fileName"
        $publishedDirectory = Join-Path $modOutput $name
        Get-ChildItem -LiteralPath $stagedDirectory -File -Recurse | ForEach-Object {
            $relative = [IO.Path]::GetRelativePath($stagedDirectory, $_.FullName)
            $publishedFile = Join-Path $publishedDirectory $relative
            New-Item -ItemType Directory -Path (Split-Path -Parent $publishedFile) -Force | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $publishedFile -Force
            [pscustomobject]@{ Path = $publishedFile; FileName = "Mods/$name/$($relative.Replace('\', '/'))" }
        }
    }
}

function Add-FileToArchive($archive, [string]$filePath, [string]$fileName, [bool]$executable, $level) {
    $entry = $archive.CreateEntry($fileName, $level)
    if ($executable) {
        # 0100755 (rwxr-xr-x) in the high 16 bits of the external attributes.
        $entry.ExternalAttributes = -2115174400
    }

    $entryStream = $entry.Open()
    try {
        $sourceStream = [IO.File]::OpenRead($filePath)
        try {
            $sourceStream.CopyTo($entryStream)
        } finally {
            $sourceStream.Dispose()
        }
    } finally {
        $entryStream.Dispose()
    }
}

Push-Location -LiteralPath $PSScriptRoot
$previousNodeReuse = $env:MSBUILDDISABLENODEREUSE
if ($concurrent) {
    $env:MSBUILDDISABLENODEREUSE = '1'
}
try {
    New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

    $logDirectory = Join-Path $artifactsDirectory 'logs'
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    Restore-ModPackages
    if (-not $SkipAndroid) {
        Restore-AndroidPackage
    }
    Restore-PublishInputs

    $publishedFiles = [System.Collections.Generic.List[object]]::new()
    if (-not $concurrent) {
        foreach ($targetRuntime in $Runtime) {
            $publish = Start-Publish $editorProject 'SharpFAI.Editor' $targetRuntime $logDirectory
            $stagedExe = Complete-Publish $publish
            $publishedFiles.Add((Move-PublishedFile $stagedExe (Get-EditorFileName $targetRuntime) $targetRuntime))
        }

        $publishedMods = @(Publish-ModPackages)
    }
    else {
        # Mods build while the runtime bundles are compressed; each runtime writes its own
        # intermediate directory, so the concurrent publishes do not share state.
        $publishes = @($Runtime | ForEach-Object { Start-Publish $editorProject 'SharpFAI.Editor' $_ $logDirectory })
        $publishedMods = @(Publish-ModPackages)
        foreach ($publish in $publishes) {
            $stagedExe = Complete-Publish $publish
            $publishedFiles.Add((Move-PublishedFile $stagedExe (Get-EditorFileName $publish.Runtime) $publish.Runtime))
        }
    }

    if (-not $SkipAndroid) {
        Publish-AndroidPackage $logDirectory
    }

    if ($SkipZip) {
        Write-Host ("Publish finished in {0:N1} seconds (ZIP skipped)." -f $scriptStarted.Elapsed.TotalSeconds)
        return
    }

    $zipPath = Join-Path $publishDirectory "SharpFAI.Editor-MultiPlatforms-$version.zip"
    $fontLicense = Join-Path $sourceDirectory 'SharpFAI.Player/Resources/Fonts/NotoSansCJK-LICENSE.txt'
    $zipLevel = if ($FastZip) { [IO.Compression.CompressionLevel]::Fastest } else { [IO.Compression.CompressionLevel]::Optimal }
    Add-Type -AssemblyName System.IO.Compression
    $zipStream = [IO.File]::Open($zipPath, [IO.FileMode]::Create)
    try {
        $archive = [IO.Compression.ZipArchive]::new($zipStream, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($file in $publishedFiles) {
                Add-FileToArchive $archive $file.Path $file.FileName ($file.Runtime -ne 'win-x64') $zipLevel
            }
            foreach ($mod in $publishedMods) {
                Add-FileToArchive $archive $mod.Path $mod.FileName $false $zipLevel
            }
            Add-FileToArchive $archive $fontLicense 'NotoSansCJK-LICENSE.txt' $false $zipLevel
        } finally {
            $archive.Dispose()
        }
    } finally {
        $zipStream.Dispose()
    }
    Write-Host "Published $zipPath"
    Write-Host ("Publish finished in {0:N1} seconds." -f $scriptStarted.Elapsed.TotalSeconds)
} finally {
    $env:MSBUILDDISABLENODEREUSE = $previousNodeReuse
    Pop-Location
}
