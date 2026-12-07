# Builds dist\DoorCam-Setup.exe (and dist\DoorCam.apk with -Apk).
#   powershell -ExecutionPolicy Bypass -File windows\build.ps1 [-Apk]
# Needs: Windows (.NET Framework 4.x compiler, ships with Windows), Node.js + npm on PATH.
# The installer bundles the node.exe found on PATH. It does NOT bundle ffmpeg: setup installs it with winget.
param([switch]$Apk)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, System.IO.Compression.FileSystem

$Root = Split-Path -Parent $PSScriptRoot
$Win = $PSScriptRoot
$Build = Join-Path $Win 'build'
$Dist = Join-Path $Root 'dist'
$Payload = Join-Path $Build 'payload'
$Csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$Fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
if (-not (Test-Path $Csc)) { throw ".NET Framework 4 compiler not found at $Csc" }

Remove-Item $Build -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $Build, $Dist, $Payload | Out-Null

function Step($t) { Write-Host "== $t" -ForegroundColor Cyan }

# ---------- icon (PNG-in-ICO, 16..256 px) ----------
Step 'Icon'
function Draw-Icon([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $k = $s / 64.0
    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 14 * $k; $d = 2 * $r
    $bg.AddArc(0, 0, $d, $d, 180, 90); $bg.AddArc($s - $d, 0, $d, $d, 270, 90)
    $bg.AddArc($s - $d, $s - $d, $d, $d, 0, 90); $bg.AddArc(0, $s - $d, $d, $d, 90, 90); $bg.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(23, 27, 34))), $bg)
    $body = New-Object System.Drawing.Drawing2D.GraphicsPath
    $x = 20 * $k; $y = 8 * $k; $w = 24 * $k; $h = 48 * $k; $rr = 12 * $k; $dd = 2 * $rr
    $body.AddArc($x, $y, $dd, $dd, 180, 90); $body.AddArc($x + $w - $dd, $y, $dd, $dd, 270, 90)
    $body.AddArc($x + $w - $dd, $y + $h - $dd, $dd, $dd, 0, 90); $body.AddArc($x, $y + $h - $dd, $dd, $dd, 90, 90); $body.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(42, 49, 61))), $body)
    $blue = [System.Drawing.Color]::FromArgb(78, 161, 255)
    $g.DrawEllipse((New-Object System.Drawing.Pen $blue, ([single](3 * $k))), [single](25 * $k), [single](15 * $k), [single](14 * $k), [single](14 * $k))
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $blue), [single](27 * $k), [single](37 * $k), [single](10 * $k), [single](10 * $k))
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return , $ms.ToArray()
}
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = $sizes | ForEach-Object { , (Draw-Icon $_) }
$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ico
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($sz % 256)); $bw.Write([byte]($sz % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush()
$IconFile = Join-Path $Build 'doorcam.ico'
[IO.File]::WriteAllBytes($IconFile, $ico.ToArray())

# ---------- tray app ----------
Step 'Tray app (DoorCam.exe)'
& $Csc /nologo /target:winexe /optimize+ /debug- "/out:$Payload\DoorCam.exe" "/win32icon:$IconFile" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
    (Join-Path $Win 'tray\DoorCamTray.cs')
if ($LASTEXITCODE -ne 0) { throw 'tray compile failed' }

# ---------- Android app (optional) ----------
$ServerSrc = Join-Path $Root 'server'
$ApkOut = Join-Path $Root 'android\app\build\outputs\apk\release\app-release.apk'
if ($Apk) {
    Step 'Android app'
    Push-Location (Join-Path $Root 'android')
    & .\gradlew.bat assembleRelease --no-daemon -q
    $code = $LASTEXITCODE
    Pop-Location
    if ($code -ne 0) { throw 'APK build failed' }
}

# ---------- server ----------
Step 'Server files'
$Srv = Join-Path $Payload 'server'
New-Item -ItemType Directory -Force $Srv | Out-Null
foreach ($i in 'index.mjs', 'login.mjs', 'package.json', 'package-lock.json', 'lib', 'public') {
    Copy-Item (Join-Path $ServerSrc $i) $Srv -Recurse
}
if (Test-Path $ApkOut) {
    Copy-Item $ApkOut (Join-Path $Srv 'doorcam.apk')
    # version of the bundled APK, so the phone app can tell it's out of date
    $gradle = Get-Content (Join-Path $Root 'android\app\build.gradle.kts') -Raw
    $vc = [int]([regex]::Match($gradle, 'versionCode\s*=\s*(\d+)').Groups[1].Value)
    $vn = [regex]::Match($gradle, 'versionName\s*=\s*"([^"]+)"').Groups[1].Value
    [IO.File]::WriteAllText((Join-Path $Srv 'apk.json'), (@{ versionCode = $vc; versionName = $vn } | ConvertTo-Json -Compress))
}
else { Write-Warning 'No APK built (use -Apk); the web page will not offer the Android download.' }

Step 'Clean npm install (production only, no install scripts)'
Push-Location $Srv
& npm ci --omit=dev --ignore-scripts --no-audit --no-fund --loglevel=error
$code = $LASTEXITCODE
Pop-Location
if ($code -ne 0) { throw 'npm ci failed' }
# trim: unused ffmpeg copy, source maps, type defs, hls.js extras
$nm = Join-Path $Srv 'node_modules'
Remove-Item (Join-Path $nm 'ffmpeg-for-homebridge\ffmpeg*') -Force -ErrorAction SilentlyContinue
Get-ChildItem (Join-Path $nm 'hls.js') -Exclude 'dist', 'package.json', 'LICENSE' | Remove-Item -Recurse -Force
Get-ChildItem (Join-Path $nm 'hls.js\dist') -Exclude 'hls.min.js' | Remove-Item -Recurse -Force
Get-ChildItem $nm -Recurse -File -Include '*.map', '*.d.ts', '*.d.mts', '*.d.cts', '*.tsbuildinfo' | Remove-Item -Force
Remove-Item (Join-Path $nm '@types') -Recurse -Force -ErrorAction SilentlyContinue

# ---------- node runtime ----------
Step 'Node.js runtime'
$NodeSrc = (Get-Command node).Source
New-Item -ItemType Directory -Force (Join-Path $Payload 'node') | Out-Null
Copy-Item $NodeSrc (Join-Path $Payload 'node\node.exe')
$nodeLicense = Join-Path (Split-Path $NodeSrc) 'LICENSE'
if (Test-Path $nodeLicense) { Copy-Item $nodeLicense (Join-Path $Payload 'node\LICENSE') }
Write-Host "  bundled Node $(& $NodeSrc --version)"

Copy-Item (Join-Path $Root 'LICENSE') $Payload -ErrorAction SilentlyContinue
Copy-Item (Join-Path $Win 'THIRD-PARTY-NOTICES.txt') $Payload -ErrorAction SilentlyContinue

# ---------- privacy check: nothing from this machine/user may ship ----------
Step 'Checking payload for personal data'
$bad = @('config.json', 'ring-token.json', 'clips.json', 'recorder.log', 'local-login.token')
$found = Get-ChildItem $Payload -Recurse -File | Where-Object { $bad -contains $_.Name -and $_.DirectoryName -notmatch 'node_modules' }
if ($found) { throw "Refusing to package personal files: $($found.FullName -join ', ')" }
if (Test-Path (Join-Path $Srv 'data')) { throw 'Refusing to package a data folder' }
$textFiles = Get-ChildItem $Payload -Recurse -File -Include *.js, *.mjs, *.cjs, *.json, *.html, *.css, *.txt, *.md
$ownFiles = $textFiles | Where-Object { $_.FullName -notmatch '\\node_modules\\' }
# Anywhere: this PC's name and profile path. In our own files: the user name too.
$checks = @(
    @{ n = $env:COMPUTERNAME; files = $textFiles },
    @{ n = $env:USERPROFILE; files = $textFiles },
    @{ n = $env:USERPROFILE.Replace('\', '/'); files = $textFiles },
    @{ n = $env:USERNAME; files = $ownFiles }
)
$needles = @($env:USERNAME, $env:COMPUTERNAME, $env:USERPROFILE) | Where-Object { $_ -and $_.Length -ge 4 }
foreach ($c in $checks) {
    if (-not $c.n -or $c.n.Length -lt 4) { continue }
    $hit = $c.files | Select-String -SimpleMatch -Pattern $c.n -List | Select-Object -First 3
    if ($hit) { throw "Found '$($c.n)' in: $($hit.Path -join ', ')" }
}
foreach ($n in $needles) {
    foreach ($exe in (Join-Path $Payload 'DoorCam.exe')) {
        if ([Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes($exe)) -match [regex]::Escape($n) -or
            [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($exe)) -match [regex]::Escape($n)) { throw "Found '$n' inside $exe" }
    }
}

# ---------- zip + setup exe ----------
Step 'Packing'
$Zip = Join-Path $Build 'payload.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($Payload, $Zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Step 'Installer (DoorCam-Setup.exe)'
$SetupExe = Join-Path $Dist 'DoorCam-Setup.exe'
& $Csc /nologo /target:winexe /optimize+ /debug- "/out:$SetupExe" "/win32icon:$IconFile" "/resource:$Zip,payload.zip" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll "/r:$Fw\System.IO.Compression.dll" "/r:$Fw\System.IO.Compression.FileSystem.dll" `
    (Join-Path $Win 'setup\Setup.cs')
if ($LASTEXITCODE -ne 0) { throw 'setup compile failed' }
if (Test-Path (Join-Path $Srv 'doorcam.apk')) { Copy-Item (Join-Path $Srv 'doorcam.apk') (Join-Path $Dist 'DoorCam.apk') -Force }

Get-ChildItem $Dist | ForEach-Object { Write-Host ("  {0}  {1:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
Write-Host 'Done.' -ForegroundColor Green
