function Get-ImageAssessment {
    param([string]$Name, [string]$Kind, [object]$Report)
    if ($Kind -notin 'runtime','base','development' -or $Report.SchemaVersion -ne 2 -or
        !$Report.Metadata.OS.Family -or !$Report.Metadata.ImageID -or
        !($Report.Results | Where-Object Class -eq 'os-pkgs')) {
        throw "Missing OS inventory or invalid scan for $Name"
    }
    if ($Kind -eq 'runtime' -and $Name -in 'api','worker' -and
        !($Report.Results | Where-Object { $_.Target -ieq "app/RetailFlow.$Name.deps.json" })) {
        throw "Missing application package scan for $Name"
    }
    $findings = @(
        foreach ($target in $Report.Results) {
            foreach ($item in $target.Vulnerabilities) {
                if (!$item.VulnerabilityID -or !$item.Severity) { throw "Malformed advisory for $Name" }
                $item | Select-Object VulnerabilityID, PkgName, InstalledVersion, FixedVersion, Severity
            }
        }
    )
    $high = @($findings | Where-Object Severity -in 'HIGH','CRITICAL')
    [ordered]@{
        name = $Name
        kind = $Kind
        imageId = $Report.Metadata.ImageID
        os = $Report.Metadata.OS.Family
        endOfLife = [bool]$Report.Metadata.OS.EOSL
        total = $findings.Count
        highCritical = $high.Count
        fixableHighCritical = @($high | Where-Object FixedVersion).Count
        blocked = [bool]($Report.Metadata.OS.EOSL -or ($Kind -eq 'runtime' -and $high.Count))
        findings = $findings
    }
}
