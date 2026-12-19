param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $repositoryRoot
try {
    function Invoke-DotNet {
        param([Parameter(Mandatory = $true)][string[]]$Arguments)
        & dotnet @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
        }
    }

    $projects = @(
        'ain console\ain console.csproj',
        'ain console.Tests\ain console.Tests.csproj',
        'ain console.Benchmarks\ain console.Benchmarks.csproj'
    )
    foreach ($project in $projects) {
        Invoke-DotNet -Arguments @('restore', $project, '--ignore-failed-sources')
    }

    Invoke-DotNet -Arguments @(
        'build', 'ain console\ain console.csproj', '--no-restore', '-c', $Configuration
    )

    # Every project is a solution member. Avoid MSBuild resolving project references twice.
    Invoke-DotNet -Arguments @(
        'build', 'ain console.slnx', '--no-restore', '-c', $Configuration, '-m:1',
        '-p:BuildProjectReferences=false'
    )
    Invoke-DotNet -Arguments @(
        'run', '--project', 'ain console.Tests\ain console.Tests.csproj', '-c', $Configuration, '--no-build'
    )
}
finally {
    Pop-Location
}
