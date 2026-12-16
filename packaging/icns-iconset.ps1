# macOS package icon (D-PKG-005 5.4), called by build-macos.sh.
#   -Split <vela.icns> -IconSet <dir>   writes the .icns PNG entries as an iconset (the ten file names iconutil wants)
#   -Check <vela.icns>                  fails unless the 16/32 px ARGB entries iconutil wrote have a transparent corner
# Why not "iconutil -c iconset": it decodes the PNG data of icp4/icp5 (16/32 px) as raw pixels, so the 16/32 px images come out as
# coloured noise (1.0.1 test dmg, owner 12-15: Finder list view showed it).
param([string]$Split, [string]$IconSet, [string]$Check)
$ErrorActionPreference = 'Stop'

function Get-IcnsEntries([string]$path) {
    $d = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $path).ProviderPath)
    if ([Text.Encoding]::ASCII.GetString($d, 0, 4) -ne 'icns') { throw "$path is not an .icns file" }
    $i = 8
    while ($i + 8 -le $d.Length) {
        $type = [Text.Encoding]::ASCII.GetString($d, $i, 4)
        $len = ([int]$d[$i + 4] -shl 24) -bor ([int]$d[$i + 5] -shl 16) -bor ([int]$d[$i + 6] -shl 8) -bor [int]$d[$i + 7]
        if ($len -lt 8 -or $i + $len -gt $d.Length) { throw "$path has a damaged entry $type" }
        [pscustomobject]@{ Type = $type; Data = [byte[]]$d[($i + 8)..($i + $len - 1)] }
        $i += $len
    }
}

if ($Split) {
    $names = @{ icp4 = 'icon_16x16'; icp5 = 'icon_32x32'; ic11 = 'icon_16x16@2x'; ic12 = 'icon_32x32@2x'; ic07 = 'icon_128x128'
        ic13 = 'icon_128x128@2x'; ic08 = 'icon_256x256'; ic14 = 'icon_256x256@2x'; ic09 = 'icon_512x512'; ic10 = 'icon_512x512@2x' }
    New-Item -ItemType Directory -Force $IconSet | Out-Null
    $written = @{}
    foreach ($e in Get-IcnsEntries $Split) {
        if (-not $names.ContainsKey($e.Type)) { continue }
        $png = $e.Data.Length -gt 8 -and $e.Data[0] -eq 0x89 -and $e.Data[1] -eq 0x50 -and $e.Data[2] -eq 0x4E -and $e.Data[3] -eq 0x47
        if (-not $png) { throw "$($e.Type) in $Split is not PNG" }
        [IO.File]::WriteAllBytes((Join-Path (Resolve-Path -LiteralPath $IconSet).ProviderPath ($names[$e.Type] + '.png')), $e.Data)
        $written[$e.Type] = $true
    }
    $missing = $names.Keys | Where-Object { -not $written.ContainsKey($_) }
    if ($missing) { throw "$Split has no $($missing -join ', ')" }
}

if ($Check) {
    # ARGB entry: 'ARGB', then the A, R, G and B planes, each PackBits-compressed (n < 128: n+1 literal bytes; else a run of n-125).
    $sizes = @{ ic04 = 16; ic05 = 32 }
    $seen = 0
    foreach ($e in Get-IcnsEntries $Check) {
        if (-not $sizes.ContainsKey($e.Type)) { continue }
        $n = $sizes[$e.Type]
        if ([Text.Encoding]::ASCII.GetString($e.Data, 0, 4) -ne 'ARGB') { throw "$($e.Type) is not ARGB" }
        $alpha = New-Object System.Collections.Generic.List[byte]
        $i = 4
        while ($alpha.Count -lt $n * $n) {
            $c = $e.Data[$i]; $i++
            if ($c -lt 128) { for ($k = 0; $k -le $c; $k++) { $alpha.Add($e.Data[$i + $k]) }; $i += $c + 1 }
            else { for ($k = 0; $k -lt $c - 125; $k++) { $alpha.Add($e.Data[$i]) }; $i++ }
        }
        # The tile sits inside Apple's icon grid (824 of 1024 units), so the corners are transparent.
        foreach ($p in 0, ($n - 1), ($n * ($n - 1)), ($n * $n - 1)) { if ($alpha[$p] -ne 0) { throw "$($e.Type) ($n px) has an opaque corner: decoded wrong" } }
        $seen++
    }
    if ($seen -ne 2) { throw "$Check lacks the 16/32 px ARGB entries" }
    Write-Host "icon: 16/32 px entries decode with transparent corners"
}
