#Requires -Version 5.1
<#
.SYNOPSIS
Runs the MXC ProcessContainer spike tests as a standard local user with developer mode off.

.DESCRIPTION
Setup (elevated): creates the standard local account 'mxcspike', records and turns off developer mode,
and builds the tests into a folder that account can read.
Run: starts the full test suite as 'mxcspike' (you type its password) and copies its evidence into Results.
Remove (elevated): restores developer mode, deletes the account, its profile and the built tests. Results are kept.
#>
param(
    [Parameter(Mandatory)][ValidateSet('Setup', 'Run', 'Remove')][string]$Step
)

$ErrorActionPreference = 'Stop'
$UserName = 'mxcspike'
$Root = Join-Path $env:ProgramData 'compareModels\mxcspike'
$Tests = Join-Path $Root 'tests'
$Results = Join-Path $Root 'results'
$DevModeBefore = Join-Path $Root 'devmode-before.txt'
$DevModeKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock'

function Assert-Elevated {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "Step $Step must run in an elevated PowerShell."
    }
}

switch ($Step) {
    'Setup' {
        Assert-Elevated
        New-Item -ItemType Directory -Force -Path $Root, $Results | Out-Null
        if (-not (Get-LocalUser -Name $UserName -ErrorAction SilentlyContinue)) {
            $password = Read-Host "Choose a password for the standard user '$UserName'" -AsSecureString
            New-LocalUser -Name $UserName -Password $password -AccountNeverExpires `
                -Description 'compareModels MXC spike standard user' | Out-Null
            Add-LocalGroupMember -Group 'Users' -Member $UserName
        }

        if (-not (Test-Path $DevModeBefore)) {
            $value = (Get-ItemProperty -Path $DevModeKey -ErrorAction SilentlyContinue).AllowDevelopmentWithoutDevLicense
            Set-Content -Path $DevModeBefore -Value ([int]$value)
        }
        New-Item -Path $DevModeKey -Force | Out-Null
        Set-ItemProperty -Path $DevModeKey -Name AllowDevelopmentWithoutDevLicense -Value 0 -Type DWord

        $project = Join-Path $PSScriptRoot '..\..\MxcProcessContainerFeasibility.Tests\MxcProcessContainerFeasibility.Tests.csproj'
        dotnet build $project -nologo -v q -o $Tests
        if ($LASTEXITCODE -ne 0) { throw 'Building the tests failed.' }
        icacls $Results /grant "${UserName}:(OI)(CI)M" | Out-Null
        Write-Host "Setup done. Developer mode is off. Next: .\StandardUserRun.ps1 -Step Run"
    }

    'Run' {
        $runner = Join-Path $Results 'run.ps1'
        Set-Content -Path $runner -Encoding ascii -Value @'
param([string]$Tests, [string]$Results)
$ErrorActionPreference = 'Stop'
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$profileKey = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$sid"
$env:USERPROFILE = [Environment]::ExpandEnvironmentVariables((Get-ItemProperty $profileKey).ProfileImagePath)
$env:HOME = $env:USERPROFILE
$env:APPDATA = Join-Path $env:USERPROFILE 'AppData\Roaming'
$env:LOCALAPPDATA = Join-Path $env:USERPROFILE 'AppData\Local'
$env:TEMP = Join-Path $env:LOCALAPPDATA 'Temp'
$env:TMP = $env:TEMP
$env:DOTNET_CLI_HOME = $env:USERPROFILE
New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
$env:MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY = '1'
whoami /groups /fo csv | Set-Content (Join-Path $Results 'whoami.csv')
& 'C:\Program Files\dotnet\dotnet.exe' test (Join-Path $Tests 'MxcProcessContainerFeasibility.Tests.dll') `
    --logger 'trx;LogFileName=standard-user.trx' --results-directory $Results `
    *> (Join-Path $Results 'test-output.txt')
$testExitCode = $LASTEXITCODE
Set-Content (Join-Path $Results 'exit-code.txt') $testExitCode
$evidence = Join-Path $env:LOCALAPPDATA 'compareModels\Feasibility\Evidence'
if (Test-Path $evidence) {
    Copy-Item $evidence (Join-Path $Results 'evidence') -Recurse -Force
}
exit $testExitCode
'@
        $credential = Get-Credential -UserName $UserName -Message "Password for the standard user '$UserName'"
        $process = Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
            -ArgumentList "-NoProfile -File `"$runner`" -Tests `"$Tests`" -Results `"$Results`"" `
            -Credential $credential -LoadUserProfile -WorkingDirectory $Results -Wait -WindowStyle Minimized -PassThru
        Get-Content (Join-Path $Results 'test-output.txt') -Tail 5
        Write-Host "Results: $Results"
        if ($process.ExitCode -ne 0) { throw "Standard-user tests failed (exit $($process.ExitCode)). See $Results." }
    }

    'Remove' {
        Assert-Elevated
        if (Test-Path $DevModeBefore) {
            Set-ItemProperty -Path $DevModeKey -Name AllowDevelopmentWithoutDevLicense `
                -Value ([int](Get-Content $DevModeBefore)) -Type DWord
            Remove-Item $DevModeBefore
        }
        $user = Get-LocalUser -Name $UserName -ErrorAction SilentlyContinue
        if ($user) {
            Get-CimInstance Win32_UserProfile | Where-Object SID -eq $user.SID.Value | Remove-CimInstance
            Remove-LocalUser -Name $UserName
        }
        if (Test-Path $Tests) { Remove-Item $Tests -Recurse -Force }
        Write-Host "Removed '$UserName' and restored developer mode. Results kept in $Results"
    }
}
