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
        $runner = Join-Path $Results 'run.cmd'
        Set-Content -Path $runner -Encoding ascii -Value @"
@echo off
set MXC_SPIKE_ACCEPT_REQUIRED_TELEMETRY=1
whoami /groups /fo csv > "$Results\whoami.csv"
dotnet test "$Tests\MxcProcessContainerFeasibility.Tests.dll" --logger "trx;LogFileName=standard-user.trx" --results-directory "$Results" > "$Results\test-output.txt" 2>&1
echo %ERRORLEVEL% > "$Results\exit-code.txt"
xcopy "%LOCALAPPDATA%\compareModels\Feasibility\Evidence" "$Results\evidence\" /y /q > nul
"@
        $credential = Get-Credential -UserName $UserName -Message "Password for the standard user '$UserName'"
        Start-Process -FilePath "$env:SystemRoot\System32\cmd.exe" -ArgumentList '/d', '/c', "`"$runner`"" `
            -Credential $credential -LoadUserProfile -WorkingDirectory $Results -Wait -WindowStyle Minimized
        Get-Content (Join-Path $Results 'test-output.txt') -Tail 5
        Write-Host "Results: $Results"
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
