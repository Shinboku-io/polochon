#Requires -Version 7.2
<#
.SYNOPSIS
    Prepares a dependency-only patch release of the Polochon packages whose dependencies moved.

.DESCRIPTION
    A dependency release ships the code of the latest full release (the newest 'v<major>.<minor>.<patch>'
    tag) with the central package versions of the source ref (master after a Dependabot merge), and bumps
    the patch version of the packages whose NuGet dependencies changed, and only those. The other packages
    keep their published version.

    The script:
      1. checks out the latest full release tag in a git worktree (the build tree) and copies onto its
         Directory.Packages.props the versions the source ref sets for the packages it already lists, and its
         .github directory (GITHUB_TOKEN cannot push a commit whose workflows differ from the repository's);
      2. evaluates every packable project under src/ there, for each of its target frameworks, and compares
         its non-private package dependencies (per framework, leaving out those the framework provides, as
         'dotnet pack' does) with those of its current version: the newest one on nuget.org when it is at least the one of its
         tags ('v<x.y.z>' or '<PackageId>/v<x.y.z>'), as consumers get that package even when its tags are
         missing or wrong; otherwise the project evaluated at that tag;
      3. releases a package when one of them changed, or when a Polochon package it references is released
         (so its dependency floor moves too), at its current version with the patch number bumped;
      4. commits the build tree (deterministically, so a re-run yields the same commit) and writes into the
         output directory:
           - plan.json             the packages, their versions and dependency changes;
           - versions.props        per-project <Version> and <PackageReleaseNotes>, to pass to MSBuild with
                                   -p:CustomBeforeMicrosoftCommonProps=<path>;
           - notes/<PackageId>.md  the changelog of each released package (GitHub release body);
           - summary.md            every released package's changelog in one page.

    Nothing is built, pushed or published: the Dependency release workflow does that from the build tree.

.PARAMETER SourceRef
    The commit whose central package versions are released. Defaults to HEAD.

.PARAMETER WorkDirectory
    Where the git worktrees are created. Emptied first.

.PARAMETER OutputDirectory
    Where plan.json, versions.props and the release notes are written. Emptied first.

.EXAMPLE
    pwsh eng/release/New-DependencyRelease.ps1
    Shows which packages a dependency release of HEAD would publish, and at which version.
#>
[CmdletBinding()]
param(
    [string] $SourceRef = 'HEAD',
    [string] $WorkDirectory = (Join-Path ([IO.Path]::GetTempPath()) 'polochon-dependency-release'),
    [string] $OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repositoryRoot = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $repositoryRoot 'artifacts/dependency-release'
}

$fullReleaseTagPattern = '^v(?<version>\d+\.\d+\.\d+)$'
$packageTagPattern = '^(?<id>[A-Za-z0-9_.-]+)/v(?<version>\d+\.\d+\.\d+)$'
$centralPackagesFile = 'Directory.Packages.props'
$nugetFlatContainer = 'https://api.nuget.org/v3-flatcontainer'

function Invoke-Git {
    & git -C $repositoryRoot @args
}

# The target framework a central package version applies to: the one its own or its ItemGroup's Condition
# tests ('$(TargetFramework)' == 'net10.0'), or $null when it applies to every framework.
function Get-PackageFramework([Xml.XmlElement] $node) {
    foreach ($element in @($node, $node.ParentNode)) {
        if ($element.GetAttribute('Condition') -match "'\$\(TargetFramework\)'\s*==\s*'(?<tfm>[^']+)'") {
            return $Matches.tfm
        }
    }

    return $null
}

# A dependency's key: its package id, and the target framework it applies to when it has one, e.g.
# 'Microsoft.EntityFrameworkCore (net11.0)'. A package has one version per target framework.
function Get-DependencyKey([string] $id, [string] $framework) {
    return $framework ? "$id ($framework)" : $id
}

function Get-CentralPackageVersions([string] $content) {
    $versions = [ordered]@{}
    foreach ($node in ([xml]$content).SelectNodes('//PackageVersion[@Include and @Version]')) {
        $versions[(Get-DependencyKey $node.Include (Get-PackageFramework $node))] = $node.Version
    }

    return $versions
}

# Sets, in a Directory.Packages.props content, the versions $versions gives (keyed as Get-CentralPackageVersions
# does) to the entries it lists already, and returns the new content. Whitespace and comments are kept.
function Set-CentralPackageVersions([string] $content, $versions) {
    $document = [xml]::new()
    $document.PreserveWhitespace = $true
    $document.LoadXml($content)
    foreach ($node in $document.SelectNodes('//PackageVersion[@Include and @Version]')) {
        $version = $versions[(Get-DependencyKey $node.Include (Get-PackageFramework $node))]
        if ($null -ne $version) {
            $node.SetAttribute('Version', $version)
        }
    }

    return $document.OuterXml
}

function New-Worktree([string] $name, [string] $ref) {
    $path = Join-Path $WorkDirectory $name
    Invoke-Git worktree add --quiet --detach $path $ref | Out-Null
    return $path
}

# One worktree per release the current packages were published from.
$releaseTrees = @{}
function Get-ReleaseTree([string] $tag) {
    if (-not $releaseTrees.ContainsKey($tag)) {
        $releaseTrees[$tag] = New-Worktree ('release-' + ($tag -replace '[^A-Za-z0-9.]', '-')) $tag
    }

    return $releaseTrees[$tag]
}

function Step-Patch([version] $version) {
    return [version]::new($version.Major, $version.Minor, $version.Build + 1)
}

# The NuGet dependencies of a project's package, per target framework: its package references that flow to
# consumers, with the version central package management (or a VersionOverride) gives them, keyed by package
# and framework (see Get-DependencyKey), and its Polochon project references. A package the targeted framework
# already provides is left out, as 'dotnet pack' prunes it from the package's dependencies.
function Get-ProjectDependencies([string] $projectPath) {
    $project = & dotnet msbuild $projectPath -nologo `
        -getProperty:PackageId -getProperty:TargetFramework -getProperty:TargetFrameworks |
        Out-String | ConvertFrom-Json -AsHashtable
    $frameworks = @(
        ($project.Properties['TargetFrameworks'] ? $project.Properties['TargetFrameworks'] : $project.Properties['TargetFramework']) -split ';' |
            ForEach-Object Trim | Where-Object { $_ }
    )

    $packages = [Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
    $projects = [Collections.Generic.SortedSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($framework in $frameworks) {
        $evaluation = & dotnet msbuild $projectPath -nologo "-p:TargetFramework=$framework" `
            -t:CollectPrunePackageReferences -getItem:PrunePackageReference `
            -getItem:PackageReference -getItem:PackageVersion -getItem:ProjectReference |
            Out-String | ConvertFrom-Json -AsHashtable

        $central = @{}
        foreach ($item in @($evaluation.Items['PackageVersion'] ?? @())) {
            $central[$item.Identity] = $item.Version
        }

        $pruned = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($item in @($evaluation.Items['PrunePackageReference'] ?? @())) {
            [void]$pruned.Add($item.Identity)
        }

        foreach ($item in @($evaluation.Items['PackageReference'] ?? @())) {
            if ($item['PrivateAssets'] -eq 'all' -or $item['IsImplicitlyDefined'] -eq 'true' -or $pruned.Contains($item.Identity)) {
                continue
            }

            $version = $item['VersionOverride'] ? $item['VersionOverride'] : ($item['Version'] ? $item['Version'] : $central[$item.Identity])
            $packages[(Get-DependencyKey $item.Identity $framework)] = $version ?? '(unversioned)'
        }

        foreach ($item in @($evaluation.Items['ProjectReference'] ?? @())) {
            [void]$projects.Add([IO.Path]::GetFileNameWithoutExtension($item.Identity))
        }
    }

    return [pscustomobject]@{
        PackageId = $project.Properties['PackageId']
        Packages = $packages
        ProjectReferences = @($projects)
    }
}

# The newest stable version of a package on nuget.org, listed or not, with its NuGet dependencies other than
# Polochon packages (those follow the project references), or $null when nuget.org has none.
function Get-PublishedPackage([string] $packageId) {
    $feed = "$nugetFlatContainer/$($packageId.ToLowerInvariant())"
    $index = Invoke-RestMethod "$feed/index.json" -SkipHttpErrorCheck -StatusCodeVariable status
    if ($status -eq 404) {
        return $null
    }

    if ($status -ne 200) {
        throw "nuget.org answered $status for the versions of $packageId."
    }

    $version = @(
        $index.versions | Where-Object { $_ -match '^\d+\.\d+\.\d+$' } | ForEach-Object { [version]$_ } |
            Sort-Object -Descending
    )[0]
    if ($null -eq $version) {
        return $null
    }

    $id = $packageId.ToLowerInvariant()
    [xml]$nuspec = (Invoke-WebRequest "$feed/$version/$id.nuspec").Content
    # Dependencies are grouped by target framework ('net10.0', or '.NETCoreApp10.0' in older packages).
    $packages = [Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($dependency in $nuspec.SelectNodes("//*[local-name()='dependency']")) {
        $framework = $dependency.ParentNode.GetAttribute('targetFramework') -replace '^\.NETCoreApp(?<version>\d+\.\d+)$', 'net${version}'
        if ($dependency.id -notmatch '^Polochon(\.|$)') {
            $packages[(Get-DependencyKey $dependency.id $framework)] = $dependency.version
        }
    }

    return [pscustomobject]@{ Version = $version; Packages = $packages }
}

function Compare-Dependencies($released, $current) {
    $names = [Collections.Generic.SortedSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $released.Keys + $current.Keys | ForEach-Object { [void]$names.Add($_) }

    foreach ($name in $names) {
        $from = $released.ContainsKey($name) ? $released[$name] : $null
        $to = $current.ContainsKey($name) ? $current[$name] : $null
        if ($from -ne $to) {
            [pscustomobject]@{ Dependency = $name; From = $from; To = $to }
        }
    }
}

function Format-Version($version) {
    return $version ?? '_(none)_'
}

# --- Clean up the previous run ---------------------------------------------------------------------------

if (Test-Path $WorkDirectory) {
    Remove-Item $WorkDirectory -Recurse -Force
}

Invoke-Git worktree prune
New-Item $WorkDirectory -ItemType Directory -Force | Out-Null
if (Test-Path $OutputDirectory) {
    Remove-Item $OutputDirectory -Recurse -Force
}

New-Item (Join-Path $OutputDirectory 'notes') -ItemType Directory -Force | Out-Null

# --- Releases published so far ---------------------------------------------------------------------------

$sourceCommit = (Invoke-Git rev-parse --verify "$SourceRef^{commit}").Trim()
$sourceDate = (Invoke-Git log -1 --format=%cI $sourceCommit).Trim()

$fullReleases = @(
    Invoke-Git tag --list 'v*' | Where-Object { $_ -match $fullReleaseTagPattern } | ForEach-Object {
        [pscustomobject]@{ Tag = $_; Version = [version]$Matches.version }
    } | Sort-Object Version -Descending
)
if ($fullReleases.Count -eq 0) {
    throw "No full release tag ('v<major>.<minor>.<patch>') found: a dependency release patches an existing release."
}

$baseRelease = $fullReleases[0]

$packageReleases = @{}
foreach ($tag in Invoke-Git tag --list '*/v*') {
    if ($tag -match $packageTagPattern) {
        $packageReleases[$Matches.id] = @($packageReleases[$Matches.id] ?? @()) +
            [pscustomobject]@{ Tag = $tag; Version = [version]$Matches.version }
    }
}

# --- Build tree: the latest full release with the source ref's dependency versions -----------------------

$buildTree = New-Worktree 'build' $baseRelease.Tag
$buildPackagesFile = Join-Path $buildTree $centralPackagesFile
$buildPackagesContent = [IO.File]::ReadAllText($buildPackagesFile)
$sourceVersions = Get-CentralPackageVersions ((Invoke-Git show "${sourceCommit}:$centralPackagesFile") -join "`n")

# Only the entries the release already lists move, each for its own target framework (see Get-DependencyKey).
$buildPackagesContent = Set-CentralPackageVersions $buildPackagesContent $sourceVersions
$buildVersions = Get-CentralPackageVersions $buildPackagesContent
foreach ($entry in $buildVersions.GetEnumerator()) {
    $sourceVersion = $sourceVersions[$entry.Key]
    if ($null -ne $sourceVersion -and $sourceVersion -ne $entry.Value) {
        throw "Could not set $($entry.Key) to $sourceVersion in the build tree's $centralPackagesFile."
    }
}

[IO.File]::WriteAllText($buildPackagesFile, $buildPackagesContent)

# The release commit is pushed (as tags) with the workflow's GITHUB_TOKEN, which can never get the
# 'workflows' permission: GitHub rejects the push when the commit's workflow files differ from the default
# branch's or from its parent's. The build does not use .github, so the build tree takes the source ref's
# one, and the release commit gets the source commit as parent (see below).
git -C $buildTree rm -r --quiet --ignore-unmatch .github
if (Invoke-Git ls-tree --name-only $sourceCommit .github) {
    git -C $buildTree checkout $sourceCommit -- .github
}

# --- Which packages move ---------------------------------------------------------------------------------

$packages = [ordered]@{}
foreach ($project in Get-ChildItem (Join-Path $buildTree 'src') -Filter '*.csproj' -Recurse -Depth 1 | Sort-Object BaseName) {
    $projectPath = [IO.Path]::GetRelativePath($buildTree, $project.FullName).Replace('\', '/')
    $current = Get-ProjectDependencies $project.FullName

    # The package's current version and the commit it was released from: the newest of the latest full
    # release and the package's own dependency releases.
    $release = @(@($packageReleases[$current.PackageId] ?? @()) + $baseRelease | Sort-Object Version -Descending)[0]
    $releasedFrom = $release.Tag
    $currentVersion = $release.Version

    # nuget.org is what consumers get: when it has that version or a newer one, its dependencies are the
    # released ones and its version is taken, tag or not. A run that published but failed to push its tags,
    # followed by a newer master, must not reuse that version: NuGet would keep the old package.
    $published = Get-PublishedPackage $current.PackageId
    if ($null -ne $published -and $published.Version -ge $release.Version) {
        $releasedFrom = "nuget.org $($published.Version)"
        $currentVersion = $published.Version
        $releasedPackages = $published.Packages
    }
    else {
        $releasedPackages = (Get-ProjectDependencies (Join-Path (Get-ReleaseTree $release.Tag) $projectPath)).Packages
    }

    $changes = [Collections.Generic.List[object]]::new()
    Compare-Dependencies $releasedPackages $current.Packages | ForEach-Object { $changes.Add($_) }

    $packages[$project.BaseName] = [pscustomobject]@{
        Project = $project.BaseName
        ProjectPath = $projectPath
        PackageId = $current.PackageId
        ReleasedFrom = $releasedFrom
        CurrentVersion = $currentVersion
        NewVersion = $changes.Count -gt 0 ? (Step-Patch $release.Version) : $null
        ProjectReferences = $current.ProjectReferences
        Changes = $changes
    }
}

# A package referencing a released Polochon package is released too, so its dependency floor follows.
do {
    $cascaded = $false
    foreach ($package in $packages.Values) {
        foreach ($reference in $package.ProjectReferences) {
            $dependency = $packages[$reference]
            if ($null -eq $dependency -or $null -eq $dependency.NewVersion -or
                @($package.Changes | Where-Object Dependency -EQ $dependency.PackageId).Count -gt 0) {
                continue
            }

            $package.Changes.Add([pscustomobject]@{
                Dependency = $dependency.PackageId
                From = "$($dependency.CurrentVersion)"
                To = "$($dependency.NewVersion)"
            })
            $package.NewVersion ??= Step-Patch $package.CurrentVersion
            $cascaded = $true
        }
    }
} while ($cascaded)

$releases = @($packages.Values | Where-Object NewVersion)

# --- Release commit --------------------------------------------------------------------------------------

$shortSource = $sourceCommit.Substring(0, 7)
$releaseCommit = $null
if ($releases.Count -gt 0) {
    $message = @(
        'chore(release): dependency release'
        ''
        $releases | ForEach-Object { "$($_.PackageId) $($_.NewVersion)" }
        ''
        "Code of $($baseRelease.Tag) with the dependency versions of $sourceCommit."
    ) -join "`n"

    # Same identity, dates, parent and tree on every run: a re-run of a release yields the same commit.
    $gitEnvironment = @{
        GIT_AUTHOR_NAME = 'github-actions[bot]'
        GIT_AUTHOR_EMAIL = '41898282+github-actions[bot]@users.noreply.github.com'
        GIT_AUTHOR_DATE = $sourceDate
        GIT_COMMITTER_NAME = 'github-actions[bot]'
        GIT_COMMITTER_EMAIL = '41898282+github-actions[bot]@users.noreply.github.com'
        GIT_COMMITTER_DATE = $sourceDate
    }
    $previousEnvironment = @{}
    foreach ($variable in $gitEnvironment.GetEnumerator()) {
        $previousEnvironment[$variable.Key] = [Environment]::GetEnvironmentVariable($variable.Key)
        [Environment]::SetEnvironmentVariable($variable.Key, $variable.Value)
    }

    try {
        # Parent: the source commit, not the release tag, so the commit changes no workflow (see above).
        # The tree stays the release's code with the source ref's dependency versions and .github.
        git -C $buildTree reset --quiet --soft $sourceCommit
        git -C $buildTree commit --quiet --allow-empty --no-verify --all --message $message
    }
    finally {
        foreach ($variable in $previousEnvironment.GetEnumerator()) {
            [Environment]::SetEnvironmentVariable($variable.Key, $variable.Value)
        }
    }

    $releaseCommit = (git -C $buildTree rev-parse HEAD).Trim()
}

# --- Versions, release notes and plan --------------------------------------------------------------------

$releaseDate = ([datetimeoffset]$sourceDate).ToString('yyyy-MM-dd')
$props = [Collections.Generic.List[string]]@('<Project>')
$planPackages = foreach ($package in $packages.Values) {
    $version = $package.NewVersion ?? $package.CurrentVersion
    $props.Add('  <PropertyGroup Condition="''$(MSBuildProjectName)'' == ''{0}''">' -f $package.Project)
    $props.Add("    <Version>$version</Version>")

    $tag = $null
    $notesPath = $null
    if ($package.NewVersion) {
        $tag = "$($package.PackageId)/v$version"
        $notesPath = Join-Path $OutputDirectory "notes/$($package.PackageId).md"
        $rows = $package.Changes | ForEach-Object { "| $($_.Dependency) | $(Format-Version $_.From) | $(Format-Version $_.To) |" }
        @(
            "## $($package.PackageId) $version ($releaseDate)"
            ''
            "Dependency update of $($package.PackageId) $($package.CurrentVersion). The code is the one of the" +
                " $($baseRelease.Version) release (``$($baseRelease.Tag)``), only the dependency versions below move."
            ''
            '| Dependency | From | To |'
            '| --- | --- | --- |'
            $rows
        ) -join "`n" | Set-Content $notesPath -NoNewline

        $plainNotes = @(
            "Dependency update of $($package.PackageId) $($package.CurrentVersion), code unchanged since $($baseRelease.Version):"
            $package.Changes | ForEach-Object { "- $($_.Dependency): $($_.From ?? 'none') -> $($_.To ?? 'none')" }
        ) -join "`n"
        $props.Add("    <PackageReleaseNotes>$([Security.SecurityElement]::Escape($plainNotes))</PackageReleaseNotes>")
    }

    $props.Add('  </PropertyGroup>')

    [ordered]@{
        project = $package.Project
        projectPath = $package.ProjectPath
        packageId = $package.PackageId
        releasedFrom = $package.ReleasedFrom
        currentVersion = "$($package.CurrentVersion)"
        newVersion = $package.NewVersion ? "$($package.NewVersion)" : $null
        tag = $tag
        notes = $notesPath
        changes = @($package.Changes | ForEach-Object { [ordered]@{ dependency = $_.Dependency; from = $_.From; to = $_.To } })
    }
}

$props.Add('</Project>')
$versionsProps = Join-Path $OutputDirectory 'versions.props'
$props -join "`n" | Set-Content $versionsProps

$plan = [ordered]@{
    baseTag = $baseRelease.Tag
    sourceCommit = $sourceCommit
    buildTree = $buildTree
    releaseCommit = $releaseCommit
    versionsProps = $versionsProps
    packages = @($planPackages)
}
$planPath = Join-Path $OutputDirectory 'plan.json'
$plan | ConvertTo-Json -Depth 5 | Set-Content $planPath

$summary = [Collections.Generic.List[string]]@(
    '# Dependency release'
    ''
    "Code of ``$($baseRelease.Tag)`` with the central package versions of ``$shortSource``."
    ''
    '| Package | Version | Released |'
    '| --- | --- | --- |'
)
foreach ($package in $packages.Values) {
    $summary.Add($package.NewVersion ?
        "| $($package.PackageId) | $($package.CurrentVersion) → **$($package.NewVersion)** | yes |" :
        "| $($package.PackageId) | $($package.CurrentVersion) | no |")
}

if ($releases.Count -eq 0) {
    $summary.AddRange([string[]]@('', 'No package dependency changed: nothing to release.'))
}

foreach ($release in $releases) {
    $summary.Add('')
    $summary.Add((Get-Content (Join-Path $OutputDirectory "notes/$($release.PackageId).md") -Raw))
}

$summary -join "`n" | Set-Content (Join-Path $OutputDirectory 'summary.md')

if ($env:GITHUB_OUTPUT) {
    @(
        "released=$($releases.Count -gt 0 ? 'true' : 'false')"
        "build-tree=$buildTree"
        "release-commit=$releaseCommit"
        "versions-props=$versionsProps"
        "plan=$planPath"
    ) | Add-Content $env:GITHUB_OUTPUT
}

$packages.Values | Format-Table PackageId, CurrentVersion, NewVersion, @{ Label = 'Changes'; Expression = { $_.Changes.Dependency -join ', ' } } -AutoSize | Out-Host
Write-Host "Plan written to $planPath"
