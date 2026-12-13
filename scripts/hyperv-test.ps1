# The real Hyper-V test of the hyperv-health sensor on this Windows machine (no administrator needed, but the user must be in
# the local group "Hyper-V Administrators" - German Windows: "Hyper-V-Administratoren" - and signed in again since).
#
#   scripts/hyperv-test.ps1 -Vhdx C:\Users\<you>\VMs\matmon-test-debian\matmon-test-debian.vhdx
#   scripts/hyperv-test.ps1 -Remove        # afterwards: the VM goes, the VHDX stays
#
# The VHDX is Debian's official nocloud image (cloud.debian.org/images/cloud/bookworm/latest/debian-12-nocloud-amd64.qcow2,
# checked against SHA512SUMS) turned into a VHDX with `qemu-img convert -O vhdx -o subformat=dynamic`. It boots without an
# installer; root has no password, and the VM gets no network switch, so it is reachable from nowhere.
#
# Steps: create the VM "matmon-test-debian" (generation 1, 1 vCPU, 1 GB, the VHDX on IDE, no switch) if it is missing, start
# it, wait for its heartbeat, run DeviceSensorTests.HyperV_the_script_runs_on_this_machine with the VM running, stop it, run the
# test again with the VM off. The test runs the sensor's real script locally (as an agent on the host would) and checks the
# VM's channels and the running count.
param(
    [string] $Vhdx = (Join-Path $env:USERPROFILE 'VMs\matmon-test-debian\matmon-test-debian.vhdx'),
    [string] $Name = 'matmon-test-debian',
    [switch] $Remove
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent

try { Get-VM -ErrorAction Stop | Out-Null }
catch {
    Write-Host "Hyper-V answers: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'Add yourself to the group in an administrator PowerShell, then sign out and in again:'
    Write-Host '  Add-LocalGroupMember -SID S-1-5-32-578 -Member $env:USERDOMAIN\$env:USERNAME'
    exit 1
}

if ($Remove) {
    if (Get-VM -Name $Name -ErrorAction SilentlyContinue) {
        Stop-VM -Name $Name -TurnOff -Force -ErrorAction SilentlyContinue
        Remove-VM -Name $Name -Force
        Write-Host "VM $Name removed (the VHDX stays: $Vhdx)."
    }
    exit 0
}

if (-not (Get-VM -Name $Name -ErrorAction SilentlyContinue)) {
    if (-not (Test-Path $Vhdx)) { throw "VHDX not found: $Vhdx" }
    New-VM -Name $Name -Generation 1 -MemoryStartupBytes 1GB -VHDPath $Vhdx | Out-Null
    Set-VM -Name $Name -ProcessorCount 1 -StaticMemory -AutomaticCheckpointsEnabled $false
    Get-VMNetworkAdapter -VMName $Name | Remove-VMNetworkAdapter
    Write-Host "VM $Name created."
}

function Invoke-SensorTest([int] $running) {
    $env:MATMON_HYPERV_TEST = '1'
    $env:MATMON_HYPERV_VM = $Name
    $env:MATMON_HYPERV_RUNNING = "$running"
    dotnet test (Join-Path $repo 'tests\Matmon.Tests') -nologo -v q --filter 'FullyQualifiedName~HyperV_the_script_runs_on_this_machine'
    if ($LASTEXITCODE -ne 0) { throw "The sensor test failed with the VM $(if ($running) { 'running' } else { 'off' })." }
}

$before = @(Get-VM | Where-Object State -eq 'Running').Count
Start-VM -Name $Name
$deadline = (Get-Date).AddMinutes(3)
while ((Get-VM -Name $Name).Heartbeat -notlike 'Ok*' -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 5 }
Write-Host "Heartbeat: $((Get-VM -Name $Name).Heartbeat)"
Invoke-SensorTest ($before + 1)

Stop-VM -Name $Name -TurnOff -Force
Invoke-SensorTest $before
Write-Host "Hyper-V sensor verified with $Name running and off. Remove the VM with: scripts/hyperv-test.ps1 -Remove" -ForegroundColor Green
