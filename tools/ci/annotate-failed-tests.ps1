# Turns every failed test in the TRX files under -Directory into a GitHub error annotation,
# so the failure name and assertion message are readable from the check-run annotations API
# without a token or the job log. Always exits 0: the test step is what fails the job.
param(
    [Parameter(Mandatory = $true)][string]$Directory,
    [int]$MaxAnnotations = 10,
    [int]$MaxMessageLength = 2000
)

$ErrorActionPreference = 'Continue'

function Protect-Data([string]$s) {
    $s.Replace('%', '%25').Replace("`r", '%0D').Replace("`n", '%0A')
}
function Protect-Property([string]$s) {
    (Protect-Data $s).Replace(':', '%3A').Replace(',', '%2C')
}

$failed = New-Object System.Collections.Generic.List[object]
if (Test-Path -LiteralPath $Directory) {
    foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter *.trx -Recurse -File) {
        try {
            $xml = New-Object System.Xml.XmlDocument
            $xml.Load($file.FullName)
            $nodes = $xml.SelectNodes("//*[local-name()='UnitTestResult'][@outcome='Failed']")
            foreach ($n in $nodes) {
                $m = $n.SelectSingleNode(".//*[local-name()='ErrorInfo']/*[local-name()='Message']")
                $message = if ($m -and $m.InnerText) { $m.InnerText.Trim() } else { '(no assertion message in the TRX)' }
                $failed.Add([pscustomobject]@{ Name = $n.GetAttribute('testName'); Message = $message })
            }
        } catch {
            Write-Host "::warning::could not read $($file.Name): $($_.Exception.Message -replace '[\r\n]+', ' ')"
        }
    }
}

$shown = 0
foreach ($f in $failed) {
    if ($shown -ge $MaxAnnotations) { break }
    $msg = $f.Message
    if ($msg.Length -gt $MaxMessageLength) { $msg = $msg.Substring(0, $MaxMessageLength) + '...(truncated)' }
    Write-Host "::error title=$(Protect-Property $f.Name)::$(Protect-Data $msg)"
    $shown++
}
if ($failed.Count -gt $shown) {
    Write-Host "::error title=More failed tests::$($failed.Count - $shown) more failed tests are not annotated (limit $MaxAnnotations). See the job log."
}
exit 0
