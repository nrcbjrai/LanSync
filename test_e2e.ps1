$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $root "dist\LanSync.exe"
$tmpRoot = Join-Path $root "_e2e_tmp"

if (Test-Path $tmpRoot) { Remove-Item -Recurse -Force $tmpRoot }
$pcDir = Join-Path $tmpRoot "workspace"
$lapDir = Join-Path $tmpRoot "my-workspace"

New-Item -ItemType Directory -Path "$pcDir\src\utils", "$pcDir\docs", "$pcDir\node_modules", "$lapDir\src\utils", "$lapDir\docs" | Out-Null

$now = [DateTime]::UtcNow
$older = $now.AddHours(-2)

# 1. Identical file
[System.IO.File]::WriteAllText("$pcDir\same.txt", "hello world")
[System.IO.File]::WriteAllText("$lapDir\same.txt", "hello world")
[System.IO.File]::SetLastWriteTimeUtc("$pcDir\same.txt", $older)
[System.IO.File]::SetLastWriteTimeUtc("$lapDir\same.txt", $older)

# 2. Newer on PC (nested subfolder)
[System.IO.File]::WriteAllText("$pcDir\src\utils\app.js", "console.log('v2 from PC');")
[System.IO.File]::WriteAllText("$lapDir\src\utils\app.js", "console.log('v1');")
[System.IO.File]::SetLastWriteTimeUtc("$pcDir\src\utils\app.js", $now)
[System.IO.File]::SetLastWriteTimeUtc("$lapDir\src\utils\app.js", $older)

# 3. Newer on Laptop (nested subfolder)
[System.IO.File]::WriteAllText("$pcDir\docs\notes.md", "# old notes")
[System.IO.File]::WriteAllText("$lapDir\docs\notes.md", "# updated notes from Laptop")
[System.IO.File]::SetLastWriteTimeUtc("$pcDir\docs\notes.md", $older)
[System.IO.File]::SetLastWriteTimeUtc("$lapDir\docs\notes.md", $now)

# 4. Only on PC & Only on Laptop
[System.IO.File]::WriteAllText("$pcDir\pc-only.txt", "created on PC")
[System.IO.File]::WriteAllText("$lapDir\laptop-only.txt", "created on Laptop")

# 5. Same size & same mtime, different content (tests Deep SHA-256!)
[System.IO.File]::WriteAllText("$pcDir\same-time-diff.txt", "AAAA1111")
[System.IO.File]::WriteAllText("$lapDir\same-time-diff.txt", "BBBB2222")
[System.IO.File]::SetLastWriteTimeUtc("$pcDir\same-time-diff.txt", $older)
[System.IO.File]::SetLastWriteTimeUtc("$lapDir\same-time-diff.txt", $older)

# 6. Ignored file
[System.IO.File]::WriteAllText("$pcDir\node_modules\ignored.js", "should be ignored")

# 7. 5 MB binary file on PC for streaming + SHA-256 test
$rng = New-Object System.Random 42
$bigBytes = New-Object byte[] (5 * 1024 * 1024)
$rng.NextBytes($bigBytes)
[System.IO.File]::WriteAllBytes("$pcDir\big-binary.bin", $bigBytes)

$p1 = Start-Process -FilePath $exe -ArgumentList "--port 45781 --name TEST-PC --no-ui" -PassThru -WindowStyle Hidden
$p2 = Start-Process -FilePath $exe -ArgumentList "--port 45782 --name TEST-LAPTOP --no-ui" -PassThru -WindowStyle Hidden

try {
    Start-Sleep -Milliseconds 1200

    # Check UI serves HTML
    $html = (Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:45781/").Content
    if ($html -notmatch "LanSync") { throw "UI HTML did not load" }
    Write-Host "[PASS] Embedded Web UI loaded" -ForegroundColor Green

    # Check Remote Info
    $rInfo = Invoke-RestMethod "http://127.0.0.1:45781/api/remote/info?peer=127.0.0.1:45782"
    if ($rInfo.info.Name -ne "TEST-LAPTOP") { throw "Unexpected peer name: $($rInfo.info.Name)" }
    Write-Host "[PASS] Peer info & clock skew check OK (Peer=$($rInfo.info.Name), RTT=$($rInfo.rttMs)ms, Skew=$($rInfo.clockSkewMs)ms)" -ForegroundColor Green

    # Check Remote Browse
    $browse = Invoke-RestMethod ("http://127.0.0.1:45781/api/remote/browse?peer=127.0.0.1:45782&path=" + [Uri]::EscapeDataString($lapDir))
    $dirNames = ($browse.Entries | ForEach-Object { $_.Name }) -join ","
    if ($dirNames -notmatch "docs" -or $dirNames -notmatch "src") { throw "Browse missing subfolders: $dirNames" }
    Write-Host "[PASS] Remote folder browse OK ($dirNames)" -ForegroundColor Green

    # Compare (Deep SHA-256)
    $cmpBody = @{
        LocalRoot = $pcDir
        PeerAddress = "127.0.0.1:45782"
        RemoteRoot = $lapDir
        DeepHash = $true
        TimeToleranceSec = 2
    } | ConvertTo-Json
    $cmp = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:45781/api/compare" -ContentType "application/json" -Body $cmpBody

    $map = @{}
    foreach ($it in $cmp.Items) { $map[$it.RelPath] = $it.Status }

    if ($map["same.txt"] -ne "identical") { throw "same.txt expected identical, got $($map['same.txt'])" }
    if ($map["src/utils/app.js"] -ne "newer_local") { throw "app.js expected newer_local, got $($map['src/utils/app.js'])" }
    if ($map["docs/notes.md"] -ne "newer_remote") { throw "notes.md expected newer_remote, got $($map['docs/notes.md'])" }
    if ($map["pc-only.txt"] -ne "only_local") { throw "pc-only.txt expected only_local, got $($map['pc-only.txt'])" }
    if ($map["laptop-only.txt"] -ne "only_remote") { throw "laptop-only.txt expected only_remote, got $($map['laptop-only.txt'])" }
    if ($map["same-time-diff.txt"] -ne "different_same_time") { throw "same-time-diff.txt expected different_same_time, got $($map['same-time-diff.txt'])" }
    if ($map.ContainsKey("node_modules/ignored.js")) { throw "node_modules/ignored.js should have been ignored!" }
    Write-Host "[PASS] Deep SHA-256 recursive compare & ignore rules OK (7 items verified)" -ForegroundColor Green

    # Sync PC -> Laptop (copy_to_remote)
    $syncReq1 = @{
        LocalRoot = $pcDir
        PeerAddress = "127.0.0.1:45782"
        RemoteRoot = $lapDir
        UseRecycleBin = $false
        Actions = @(
            @{ RelPath = "src/utils/app.js"; Action = "copy_to_remote"; Size = 26; MtimeMs = 0 },
            @{ RelPath = "pc-only.txt"; Action = "copy_to_remote"; Size = 13; MtimeMs = 0 },
            @{ RelPath = "big-binary.bin"; Action = "copy_to_remote"; Size = $bigBytes.Length; MtimeMs = 0 }
        )
    } | ConvertTo-Json -Depth 4
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:45781/api/sync/start" -ContentType "application/json" -Body $syncReq1 | Out-Null

    do {
        Start-Sleep -Milliseconds 150
        $st = Invoke-RestMethod "http://127.0.0.1:45781/api/sync/status"
    } while ($st.State -eq "running")

    if ($st.State -ne "completed" -or $st.FailedFiles -ne 0) {
        throw "PC->Laptop sync failed: $($st.Errors -join '; ')"
    }

    $h1 = (Get-FileHash "$pcDir\big-binary.bin" -Algorithm SHA256).Hash
    $h2 = (Get-FileHash "$lapDir\big-binary.bin" -Algorithm SHA256).Hash
    if ($h1 -ne $h2) { throw "5MB binary SHA-256 mismatch!" }
    if ((Get-Content "$lapDir\src\utils\app.js" -Raw) -ne "console.log('v2 from PC');") { throw "app.js content mismatch" }
    Write-Host "[PASS] Sync PC -> Laptop OK (5 MB binary SHA-256 verified: $h2)" -ForegroundColor Green

    # Sync Laptop -> PC (copy_to_local)
    $syncReq2 = @{
        LocalRoot = $pcDir
        PeerAddress = "127.0.0.1:45782"
        RemoteRoot = $lapDir
        UseRecycleBin = $false
        Actions = @(
            @{ RelPath = "docs/notes.md"; Action = "copy_to_local"; Size = 27; MtimeMs = 0 },
            @{ RelPath = "laptop-only.txt"; Action = "copy_to_local"; Size = 17; MtimeMs = 0 }
        )
    } | ConvertTo-Json -Depth 4
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:45781/api/sync/start" -ContentType "application/json" -Body $syncReq2 | Out-Null

    do {
        Start-Sleep -Milliseconds 150
        $st2 = Invoke-RestMethod "http://127.0.0.1:45781/api/sync/status"
    } while ($st2.State -eq "running")

    if ($st2.State -ne "completed" -or $st2.FailedFiles -ne 0) {
        throw "Laptop->PC sync failed: $($st2.Errors -join '; ')"
    }
    if ((Get-Content "$pcDir\docs\notes.md" -Raw) -ne "# updated notes from Laptop") { throw "notes.md content mismatch" }
    if (-not (Test-Path "$pcDir\laptop-only.txt")) { throw "laptop-only.txt not downloaded" }
    Write-Host "[PASS] Sync Laptop -> PC OK" -ForegroundColor Green

    Write-Host "`nALL E2E TESTS PASSED!" -ForegroundColor Cyan
}
finally {
    if ($p1 -and -not $p1.HasExited) { Stop-Process -Id $p1.Id -Force -ErrorAction SilentlyContinue }
    if ($p2 -and -not $p2.HasExited) { Stop-Process -Id $p2.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 300
    if (Test-Path $tmpRoot) { Remove-Item -Recurse -Force $tmpRoot -ErrorAction SilentlyContinue }
}
