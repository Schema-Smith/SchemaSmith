# Create the Course 8 diagnostics baseline database on each sandbox engine, or on your own
# server's single activated engine (LEARN_SERVER): ONE EMPTY database diag_baseline. No
# schema is seeded -- the Module 1 deploy is what forges the Shop schema into the baseline.
# Re-running is safe -- creation is idempotent. PASS is reported only after the database is
# confirmed to exist (a create that silently fails reports FAIL, never a false PASS).
#
# -Reset drops and recreates it empty. Use it to return diag_baseline to a pristine state,
# for example after experimenting past Step 2 of this setup's walkthrough. Only a database
# the labs created is ever dropped -- see Remove-LabDatabase.
[CmdletBinding()]
param([switch] $Reset)

. "$PSScriptRoot\..\lab-sql.ps1"

$db = 'diag_baseline'
$labels = @{ sqlserver = 'SQL Server'; postgres = 'PostgreSQL'; mysql = 'MySQL'; mariadb = 'MariaDB' }
$failed = $false
$total = 0

foreach ($engine in Get-LabEngines) {
    Write-Host -NoNewline ("{0,-12} " -f $labels[$engine])
    $lastLabel = $labels[$engine]
    $total++
    try {
        if ($Reset) {
            $removed = Remove-LabDatabase -Engine $engine -Database $db
            if ($removed -eq 'refused') {
                throw "'$db' exists but wasn't created by the labs, so it will not be dropped. Rename or move it, then re-run."
            }
        }
        Confirm-LabDatabase -Engine $engine -Database $db | Out-Null
        Write-Host $(if ($Reset) { 'PASS (reset)' } else { 'PASS (diagnostics baseline database ready)' })
    } catch {
        Write-Host 'FAIL'
        Write-Host "    $($_.Exception.Message)"
        $failed = $true
    }
}

Write-Host ''
if (-not $failed) {
    $where = if ($total -eq 1) { $lastLabel } else { "all $total engines" }
    if ($Reset) { Write-Host "diagnostics baseline database ready on $where -- empty, ready for Module 1." }
    else { Write-Host "diagnostics baseline database in place on $where; if it already existed it was kept as it is. To start Module 1 from empty, run again with -Reset." }
    exit 0
} else {
    Write-Host 'One or more engines could not be set up. Is the sandbox up (or your own server reachable)? See Demos/Learn/README.md.'
    exit 1
}
