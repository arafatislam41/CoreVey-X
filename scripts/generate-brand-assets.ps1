# Generates original CoreVey X vector SVGs (3 concepts + 6 production SVGs),
# 12 transparent PNG sizes (16..1024), 4 real multi-resolution Windows ICOs,
# and a 1920x1080 Visual Brand Preview Sheet.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$brandDir = Join-Path $root 'assets\branding'
$conceptsDir = Join-Path $brandDir 'concepts'
$pngDir = Join-Path $brandDir 'png'
New-Item -ItemType Directory -Path $brandDir, $conceptsDir, $pngDir -Force | Out-Null

# ==============================================================================
# 1. THREE ORIGINAL VECTOR LOGO CONCEPTS (SVG)
# ==============================================================================
$conceptA = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <rect width="256" height="256" rx="44" fill="#0B1120"/>
  <!-- Concept A: Geometric CVX Monogram -->
  <path d="M92 66 H56 L36 86 V170 L56 190 H92" fill="none" stroke="#94A3B8" stroke-width="14" stroke-linecap="square" stroke-linejoin="miter"/>
  <path d="M98 76 L128 180 L158 76" fill="none" stroke="#2563EB" stroke-width="16" stroke-linecap="square" stroke-linejoin="miter"/>
  <path d="M168 72 L222 184 M222 72 L168 184" fill="none" stroke="#00D4FF" stroke-width="16" stroke-linecap="square"/>
  <rect x="190" y="123" width="10" height="10" transform="rotate(45 195 128)" fill="#0B1120" stroke="#F8FAFC" stroke-width="2.5"/>
</svg>
'@
Set-Content -Path (Join-Path $conceptsDir 'Concept-A-CVX-Monogram.svg') -Value $conceptA -Encoding UTF8

$conceptB = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <rect width="256" height="256" rx="44" fill="#0B1120"/>
  <!-- Concept B: Minimal Microprocessor Die with Internal Signal X -->
  <rect x="44" y="44" width="168" height="168" rx="22" fill="#141E30" stroke="#29384F" stroke-width="8"/>
  <!-- Precision Edge Pin Notches -->
  <g stroke="#2563EB" stroke-width="8" stroke-linecap="round">
    <line x1="88" y1="24" x2="88" y2="40"/><line x1="128" y1="24" x2="128" y2="40"/><line x1="168" y1="24" x2="168" y2="40"/>
    <line x1="88" y1="216" x2="88" y2="232"/><line x1="128" y1="216" x2="128" y2="232"/><line x1="168" y1="216" x2="168" y2="232"/>
    <line x1="24" y1="88" x2="40" y2="88"/><line x1="24" y1="128" x2="40" y2="128"/><line x1="24" y1="168" x2="40" y2="168"/>
    <line x1="216" y1="88" x2="232" y2="88"/><line x1="216" y1="128" x2="232" y2="128"/><line x1="216" y1="168" x2="232" y2="168"/>
  </g>
  <!-- Internal Signal Path X -->
  <polygon points="74,66 102,66 182,190 154,190" fill="#2563EB"/>
  <polygon points="154,66 182,66 102,190 74,190" fill="#00D4FF"/>
  <polygon points="128,110 146,128 128,146 110,128" fill="#0B1120"/>
  <polygon points="128,118 138,128 128,138 118,128" fill="#F8FAFC"/>
</svg>
'@
Set-Content -Path (Join-Path $conceptsDir 'Concept-B-Microprocessor-X.svg') -Value $conceptB -Encoding UTF8

$conceptC = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <!-- Concept C (SELECTED): Precision Geometric X with Hardware Core Die Aperture & Corner Calibration Brackets -->
  <rect x="12" y="12" width="232" height="232" rx="48" fill="#0B1120" stroke="#29384F" stroke-width="6"/>
  <!-- Subtle Corner Die Brackets -->
  <path d="M48 76 V52 H72 M184 52 H208 V76 M208 180 V204 H184 M72 204 H48 V180" fill="none" stroke="#334155" stroke-width="6" stroke-linecap="square"/>
  <!-- Primary Structural Diagonal (Royal Blue) -->
  <polygon points="56,56 96,56 200,200 160,200" fill="#2563EB"/>
  <!-- Precision Signal Diagonal (Electric Cyan) -->
  <polygon points="160,56 200,56 96,200 56,200" fill="#00D4FF"/>
  <!-- Central Precision Core Aperture (Negative Space Diamond + Arctic White Node) -->
  <polygon points="128,98 158,128 128,158 98,128" fill="#0B1120"/>
  <polygon points="128,112 144,128 128,144 112,128" fill="#F8FAFC"/>
</svg>
'@
Set-Content -Path (Join-Path $conceptsDir 'Concept-C-Precision-Sensor-X.svg') -Value $conceptC -Encoding UTF8

# ==============================================================================
# 2. SIX OFFICIAL PRODUCTION SVGs (SELECTED CONCEPT C REFINED)
# ==============================================================================
$symbolSvg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <rect x="8" y="8" width="240" height="240" rx="50" fill="#0B1120" stroke="#29384F" stroke-width="6"/>
  <path d="M46 74 V48 H72 M184 48 H210 V74 M210 182 V208 H184 M72 208 H46 V182" fill="none" stroke="#29384F" stroke-width="6" stroke-linecap="square"/>
  <polygon points="56,54 98,54 200,202 158,202" fill="#2563EB"/>
  <polygon points="158,54 200,54 98,202 56,202" fill="#00D4FF"/>
  <polygon points="128,96 160,128 128,160 96,128" fill="#0B1120"/>
  <polygon points="128,111 145,128 128,145 111,128" fill="#F8FAFC"/>
</svg>
'@
Set-Content -Path (Join-Path $brandDir 'CoreVeyX-Symbol.svg') -Value $symbolSvg -Encoding UTF8

$logoSvg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 720 180" width="720" height="180">
  <g transform="translate(16,18) scale(0.5625)">
    <rect x="8" y="8" width="240" height="240" rx="50" fill="#0B1120" stroke="#29384F" stroke-width="6"/>
    <path d="M46 74 V48 H72 M184 48 H210 V74 M210 182 V208 H184 M72 208 H46 V182" fill="none" stroke="#29384F" stroke-width="6" stroke-linecap="square"/>
    <polygon points="56,54 98,54 200,202 158,202" fill="#2563EB"/>
    <polygon points="158,54 200,54 98,202 56,202" fill="#00D4FF"/>
    <polygon points="128,96 160,128 128,160 96,128" fill="#0B1120"/>
    <polygon points="128,111 145,128 128,145 111,128" fill="#F8FAFC"/>
  </g>
  <text x="184" y="102" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="68" font-weight="600" letter-spacing="-1.2" fill="#F8FAFC">CoreVey</text>
  <g transform="translate(466,46) scale(0.32)">
    <polygon points="32,20 82,20 204,200 154,200" fill="#2563EB"/>
    <polygon points="154,20 204,20 82,200 32,200" fill="#00D4FF"/>
    <polygon points="118,84 144,110 118,136 92,110" fill="#0B1120"/>
  </g>
  <text x="186" y="138" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="19" font-weight="500" letter-spacing="1.4" fill="#94A3B8">HARDWARE INTELLIGENCE &amp; DIAGNOSTICS</text>
</svg>
'@
Set-Content -Path (Join-Path $brandDir 'CoreVeyX-Logo.svg') -Value $logoSvg -Encoding UTF8

$wordmarkSvg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 540 110" width="540" height="110">
  <text x="16" y="76" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="68" font-weight="600" letter-spacing="-1.2" fill="#0F172A">CoreVey</text>
  <g transform="translate(300,20) scale(0.32)">
    <polygon points="32,20 82,20 204,200 154,200" fill="#2563EB"/>
    <polygon points="154,20 204,20 82,200 32,200" fill="#00D4FF"/>
    <polygon points="118,84 144,110 118,136 92,110" fill="#FFFFFF"/>
  </g>
</svg>
'@
Set-Content -Path (Join-Path $brandDir 'CoreVeyX-Wordmark.svg') -Value $wordmarkSvg -Encoding UTF8

$darkSvg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 720 180" width="720" height="180">
  <rect width="720" height="180" rx="16" fill="#0B1120"/>
  <g transform="translate(24,18) scale(0.5625)">
    <rect x="8" y="8" width="240" height="240" rx="50" fill="#141E30" stroke="#29384F" stroke-width="6"/>
    <polygon points="56,54 98,54 200,202 158,202" fill="#2563EB"/>
    <polygon points="158,54 200,54 98,202 56,202" fill="#00D4FF"/>
    <polygon points="128,96 160,128 128,160 96,128" fill="#141E30"/>
    <polygon points="128,111 145,128 128,145 111,128" fill="#F8FAFC"/>
  </g>
  <text x="192" y="102" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="68" font-weight="600" letter-spacing="-1.2" fill="#F8FAFC">CoreVey</text>
  <g transform="translate(474,46) scale(0.32)">
    <polygon points="32,20 82,20 204,200 154,200" fill="#2563EB"/>
    <polygon points="154,20 204,20 82,200 32,200" fill="#00D4FF"/>
    <polygon points="118,84 144,110 118,136 92,110" fill="#0B1120"/>
  </g>
  <text x="194" y="138" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="19" font-weight="500" letter-spacing="1.4" fill="#94A3B8">HARDWARE INTELLIGENCE &amp; DIAGNOSTICS</text>
</svg>
'@
Set-Content -Path (Join-Path $brandDir 'CoreVeyX-Dark.svg') -Value $darkSvg -Encoding UTF8

$lightSvg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 720 180" width="720" height="180">
  <rect width="720" height="180" rx="16" fill="#F4F7FB"/>
  <g transform="translate(24,18) scale(0.5625)">
    <rect x="8" y="8" width="240" height="240" rx="50" fill="#FFFFFF" stroke="#DCE3EC" stroke-width="6"/>
    <polygon points="56,54 98,54 200,202 158,202" fill="#1D4ED8"/>
    <polygon points="158,54 200,54 98,202 56,202" fill="#0284C7"/>
    <polygon points="128,96 160,128 128,160 96,128" fill="#FFFFFF"/>
    <polygon points="128,111 145,128 128,145 111,128" fill="#0F172A"/>
  </g>
  <text x="192" y="102" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="68" font-weight="600" letter-spacing="-1.2" fill="#0F172A">CoreVey</text>
  <g transform="translate(474,46) scale(0.32)">
    <polygon points="32,20 82,20 204,200 154,200" fill="#1D4ED8"/>
    <polygon points="154,20 204,20 82,200 32,200" fill="#0284C7"/>
    <polygon points="118,84 144,110 118,136 92,110" fill="#F4F7FB"/>
  </g>
  <text x="194" y="138" font-family="Segoe UI Variable, Segoe UI, sans-serif" font-size="19" font-weight="500" letter-spacing="1.4" fill="#475569">HARDWARE INTELLIGENCE &amp; DIAGNOSTICS</text>
</svg>
'@
Set-Content -Path (Join-Path $brandDir 'CoreVeyX-Light.svg') -Value $lightSvg -Encoding UTF8

$monoSvg = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" width="256" height="256">
  <rect x="12" y="12" width="232" height="232" rx="48" fill="none" stroke="#0F172A" stroke-width="14"/>
  <polygon points="58,56 98,56 198,200 158,200" fill="#0F172A"/>
  <polygon points="158,56 198,56 98,200 58,200" fill="#0F172A"/>
  <polygon points="128,98 158,128 128,158 98,128" fill="#FFFFFF"/>
  <polygon points="128,113 143,128 128,143 113,128" fill="#0F172A"/>
</svg>
'@
Set-Content -Path (Join-Path $brandDir 'CoreVeyX-Monochrome.svg') -Value $monoSvg -Encoding UTF8

# ==============================================================================
# 3. HIGH-PRECISION RASTERIZER FOR ALL 12 PNG SIZES + 4 MULTI-RES WINDOWS ICOs
# ==============================================================================
function Draw-CoreVeyXSymbol {
    param(
        [System.Drawing.Graphics]$g,
        [float]$x,
        [float]$y,
        [float]$size,
        [string]$Variant = 'Primary' # Primary, Light, Monochrome, Tray, Installer, Uninstaller
    )
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $s = $size / 256.0
    $isSmall = ($size -le 24)

    $bgColor = switch ($Variant) {
        'Light' { [System.Drawing.Color]::FromArgb(255, 255, 255, 255) }
        'Monochrome' { [System.Drawing.Color]::Transparent }
        default { [System.Drawing.Color]::FromArgb(255, 11, 17, 32) } # #0B1120
    }
    $borderColor = switch ($Variant) {
        'Light' { [System.Drawing.Color]::FromArgb(255, 220, 227, 236) }
        'Monochrome' { [System.Drawing.Color]::FromArgb(255, 15, 23, 42) }
        default { [System.Drawing.Color]::FromArgb(255, 41, 56, 79) } # #29384F
    }
    $bar1Color = switch ($Variant) {
        'Light' { [System.Drawing.Color]::FromArgb(255, 29, 78, 216) } # #1D4ED8
        'Monochrome' { [System.Drawing.Color]::FromArgb(255, 15, 23, 42) }
        default { [System.Drawing.Color]::FromArgb(255, 37, 99, 235) } # #2563EB
    }
    $bar2Color = switch ($Variant) {
        'Light' { [System.Drawing.Color]::FromArgb(255, 2, 132, 199) } # #0284C7
        'Monochrome' { [System.Drawing.Color]::FromArgb(255, 15, 23, 42) }
        default { [System.Drawing.Color]::FromArgb(255, 0, 212, 255) } # #00D4FF
    }
    $nodeColor = switch ($Variant) {
        'Light' { [System.Drawing.Color]::FromArgb(255, 15, 23, 42) }
        'Monochrome' { [System.Drawing.Color]::FromArgb(255, 15, 23, 42) }
        default { [System.Drawing.Color]::FromArgb(255, 248, 250, 252) } # #F8FAFC
    }
    $apertureColor = if ($Variant -eq 'Monochrome') { [System.Drawing.Color]::White } else { $bgColor }

    # Rounded square container
    $pad = if ($isSmall) { 4.0 * $s } else { 10.0 * $s }
    $rect = [System.Drawing.RectangleF]::new($x + $pad, $y + $pad, $size - 2 * $pad, $size - 2 * $pad)
    $rad = if ($isSmall) { 36.0 * $s } else { 48.0 * $s }
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $rad * 2.0
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    if ($bgColor.A -gt 0) {
        $bgBrush = New-Object System.Drawing.SolidBrush($bgColor)
        $g.FillPath($bgBrush, $path)
        $bgBrush.Dispose()
    }
    $borderWidth = if ($Variant -eq 'Monochrome') { [math]::Max(1.5, 14.0 * $s) } elseif ($isSmall) { [math]::Max(1.0, 10.0 * $s) } else { [math]::Max(1.5, 6.0 * $s) }
    $borderPen = New-Object System.Drawing.Pen($borderColor, $borderWidth)
    $g.DrawPath($borderPen, $path)
    $borderPen.Dispose()
    $path.Dispose()

    # Subtle hardware calibration brackets on >= 48px
    if (-not $isSmall -and $size -ge 48 -and $Variant -ne 'Monochrome') {
        $bPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(170, 51, 65, 85), [math]::Max(1.5, 5.5 * $s))
        $g.DrawLines($bPen, [System.Drawing.PointF[]]@([System.Drawing.PointF]::new($x+44*$s,$y+72*$s),[System.Drawing.PointF]::new($x+44*$s,$y+44*$s),[System.Drawing.PointF]::new($x+72*$s,$y+44*$s)))
        $g.DrawLines($bPen, [System.Drawing.PointF[]]@([System.Drawing.PointF]::new($x+184*$s,$y+44*$s),[System.Drawing.PointF]::new($x+212*$s,$y+44*$s),[System.Drawing.PointF]::new($x+212*$s,$y+72*$s)))
        $g.DrawLines($bPen, [System.Drawing.PointF[]]@([System.Drawing.PointF]::new($x+212*$s,$y+184*$s),[System.Drawing.PointF]::new($x+212*$s,$y+212*$s),[System.Drawing.PointF]::new($x+184*$s,$y+212*$s)))
        $g.DrawLines($bPen, [System.Drawing.PointF[]]@([System.Drawing.PointF]::new($x+72*$s,$y+212*$s),[System.Drawing.PointF]::new($x+44*$s,$y+212*$s),[System.Drawing.PointF]::new($x+44*$s,$y+184*$s)))
        $bPen.Dispose()
    }

    # Geometric X bars (slightly bolder for small sizes <=24px for crisp taskbar/tray legibility)
    $m = if ($isSmall) { 44.0 } else { 54.0 }
    $w = if ($isSmall) { 50.0 } else { 44.0 }
    $p1 = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($x + $m*$s, $y + $m*$s),
        [System.Drawing.PointF]::new($x + ($m+$w)*$s, $y + $m*$s),
        [System.Drawing.PointF]::new($x + (256-$m)*$s, $y + (256-$m)*$s),
        [System.Drawing.PointF]::new($x + (256-$m-$w)*$s, $y + (256-$m)*$s)
    )
    $p2 = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($x + (256-$m-$w)*$s, $y + $m*$s),
        [System.Drawing.PointF]::new($x + (256-$m)*$s, $y + $m*$s),
        [System.Drawing.PointF]::new($x + ($m+$w)*$s, $y + (256-$m)*$s),
        [System.Drawing.PointF]::new($x + $m*$s, $y + (256-$m)*$s)
    )
    $b1 = New-Object System.Drawing.SolidBrush($bar1Color)
    $b2 = New-Object System.Drawing.SolidBrush($bar2Color)
    $g.FillPolygon($b1, $p1)
    $g.FillPolygon($b2, $p2)
    $b1.Dispose(); $b2.Dispose()

    # Central negative-space core diamond + Arctic White sensor node
    $apR = if ($isSmall) { 26.0 } else { 32.0 }
    $apPts = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($x + 128*$s, $y + (128-$apR)*$s),
        [System.Drawing.PointF]::new($x + (128+$apR)*$s, $y + 128*$s),
        [System.Drawing.PointF]::new($x + 128*$s, $y + (128+$apR)*$s),
        [System.Drawing.PointF]::new($x + (128-$apR)*$s, $y + 128*$s)
    )
    $apBrush = New-Object System.Drawing.SolidBrush($apertureColor)
    $g.FillPolygon($apBrush, $apPts)
    $apBrush.Dispose()

    if (-not $isSmall -or $size -ge 20) {
        $nR = if ($isSmall) { 12.0 } else { 16.0 }
        $nPts = [System.Drawing.PointF[]]@(
            [System.Drawing.PointF]::new($x + 128*$s, $y + (128-$nR)*$s),
            [System.Drawing.PointF]::new($x + (128+$nR)*$s, $y + 128*$s),
            [System.Drawing.PointF]::new($x + 128*$s, $y + (128+$nR)*$s),
            [System.Drawing.PointF]::new($x + (128-$nR)*$s, $y + 128*$s)
        )
        $nBrush = New-Object System.Drawing.SolidBrush($nodeColor)
        $g.FillPolygon($nBrush, $nPts)
        $nBrush.Dispose()
    }

    # Optional clean Installer / Uninstaller corner badge
    if ($Variant -eq 'Installer' -or $Variant -eq 'Uninstaller') {
        $badgeColor = if ($Variant -eq 'Installer') { [System.Drawing.Color]::FromArgb(255, 34, 197, 94) } else { [System.Drawing.Color]::FromArgb(255, 239, 68, 68) }
        $br = 46.0 * $s
        $bx = $x + 196.0 * $s - $br
        $by = $y + 196.0 * $s - $br
        $bb = New-Object System.Drawing.SolidBrush($badgeColor)
        $g.FillEllipse($bb, $bx, $by, $br * 2, $br * 2)
        $bb.Dispose()
        $wPen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [math]::Max(1.5, 10.0 * $s))
        $wPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $wPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $cx = $x + 196.0 * $s; $cy = $y + 196.0 * $s
        if ($Variant -eq 'Installer') {
            $g.DrawLine($wPen, $cx, $cy - 18*$s, $cx, $cy + 16*$s)
            $g.DrawLine($wPen, $cx - 14*$s, $cy + 4*$s, $cx, $cy + 18*$s)
            $g.DrawLine($wPen, $cx + 14*$s, $cy + 4*$s, $cx, $cy + 18*$s)
        } else {
            $g.DrawLine($wPen, $cx - 15*$s, $cy - 15*$s, $cx + 15*$s, $cy + 15*$s)
            $g.DrawLine($wPen, $cx + 15*$s, $cy - 15*$s, $cx - 15*$s, $cy + 15*$s)
        }
        $wPen.Dispose()
    }
}

function New-SymbolBitmap([int]$size, [string]$Variant = 'Primary') {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    Draw-CoreVeyXSymbol -g $g -x 0 -y 0 -size $size -Variant $Variant
    $g.Dispose()
    return $bmp
}

function Write-MultiResIco([string]$OutPath, [string]$Variant, [int[]]$Sizes) {
    $pngStreams = New-Object System.Collections.Generic.List[byte[]]
    foreach ($sz in $Sizes) {
        $bmp = New-SymbolBitmap -size $sz -Variant $Variant
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngStreams.Add($ms.ToArray())
        $ms.Dispose()
        $bmp.Dispose()
    }

    $fs = [System.IO.File]::Create($OutPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([uint16]0) # Reserved
    $bw.Write([uint16]1) # Icon type
    $bw.Write([uint16]$Sizes.Length)

    $offset = 6 + (16 * $Sizes.Length)
    for ($i = 0; $i -lt $Sizes.Length; $i++) {
        $sz = $Sizes[$i]
        $data = $pngStreams[$i]
        $bSz = [byte]0
        if ($sz -lt 256) { $bSz = [byte]$sz }
        $bw.Write($bSz)
        $bw.Write($bSz)
        $bw.Write([byte]0) # Color palette
        $bw.Write([byte]0) # Reserved
        $bw.Write([uint16]1) # Color planes
        $bw.Write([uint16]32) # Bits per pixel
        $bw.Write([uint32]$data.Length)
        $bw.Write([uint32]$offset)
        $offset += $data.Length
    }
    foreach ($data in $pngStreams) { $bw.Write($data) }
    $bw.Flush(); $bw.Dispose(); $fs.Dispose()
}

# Export all 12 transparent PNG sizes
$pngSizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256, 512, 1024)
foreach ($sz in $pngSizes) {
    $bmp = New-SymbolBitmap -size $sz -Variant 'Primary'
    $bmp.Save((Join-Path $pngDir "CoreVeyX-Symbol-$sz.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

# Export all 4 real multi-resolution Windows ICOs
$icoSizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
Write-MultiResIco (Join-Path $brandDir 'CoreVeyX-Icon.ico') 'Primary' $icoSizes
Write-MultiResIco (Join-Path $brandDir 'CoreVeyX-Tray.ico') 'Tray' @(16, 20, 24, 32, 48, 64)
Write-MultiResIco (Join-Path $brandDir 'CoreVeyX-Installer.ico') 'Installer' $icoSizes
Write-MultiResIco (Join-Path $brandDir 'CoreVeyX-Uninstaller.ico') 'Uninstaller' $icoSizes

# Replace app.ico in App Assets (used by App, Tray, and Setup)
Copy-Item (Join-Path $brandDir 'CoreVeyX-Icon.ico') (Join-Path $root 'src\CoreVeyX.App\Assets\app.ico') -Force

# ==============================================================================
# 4. VISUAL BRAND PREVIEW SHEET (1920x1080 PNG)
# ==============================================================================
$sheet = New-Object System.Drawing.Bitmap(1920, 1080, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($sheet)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit
$g.Clear([System.Drawing.Color]::FromArgb(255, 11, 17, 32))

$fTitle = New-Object System.Drawing.Font('Segoe UI', 40, [System.Drawing.FontStyle]::Bold)
$fSub = New-Object System.Drawing.Font('Segoe UI', 16, [System.Drawing.FontStyle]::Regular)
$fLabel = New-Object System.Drawing.Font('Segoe UI', 13, [System.Drawing.FontStyle]::Bold)
$fMono = New-Object System.Drawing.Font('Consolas', 12, [System.Drawing.FontStyle]::Regular)
$brWhite = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 248, 250, 252))
$brSlate = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 148, 163, 184))
$brNavy = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 15, 23, 42))
$brCard = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 20, 30, 48))
$brLightCard = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 244, 247, 251))
$penBorder = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 41, 56, 79), 2)

# Header
Draw-CoreVeyXSymbol -g $g -x 64 -y 44 -size 96 -Variant 'Primary'
$g.DrawString('CoreVey X', $fTitle, $brWhite, 180, 44)
$g.DrawString('HARDWARE INTELLIGENCE & DIAGNOSTICS  ·  BRAND IDENTITY SHEET (v1.5.0-beta)', $fSub, $brSlate, 184, 108)

# Row 1: Dark, Light, Monochrome panels
$g.FillRectangle($brCard, 64, 180, 560, 320); $g.DrawRectangle($penBorder, 64, 180, 560, 320)
$g.DrawString('DARK BACKGROUND (PRIMARY)', $fLabel, $brSlate, 88, 200)
Draw-CoreVeyXSymbol -g $g -x 92 -y 260 -size 160 -Variant 'Primary'
$g.DrawString('CoreVey X', $fTitle, $brWhite, 276, 290)
$g.DrawString('Hardware Intelligence & Diagnostics', $fSub, $brSlate, 280, 354)

$g.FillRectangle($brLightCard, 660, 180, 560, 320); $g.DrawRectangle($penBorder, 660, 180, 560, 320)
$g.DrawString('LIGHT BACKGROUND', $fLabel, $brNavy, 684, 200)
Draw-CoreVeyXSymbol -g $g -x 688 -y 260 -size 160 -Variant 'Light'
$g.DrawString('CoreVey X', $fTitle, $brNavy, 872, 290)
$g.DrawString('Hardware Intelligence & Diagnostics', $fSub, $brNavy, 876, 354)

$g.FillRectangle($brLightCard, 1256, 180, 600, 320); $g.DrawRectangle($penBorder, 1256, 180, 600, 320)
$g.DrawString('MONOCHROME', $fLabel, $brNavy, 1280, 200)
Draw-CoreVeyXSymbol -g $g -x 1292 -y 260 -size 160 -Variant 'Monochrome'
$g.DrawString('CoreVey X', $fTitle, $brNavy, 1480, 290)
$g.DrawString('High-Contrast Print & Single-Color', $fSub, $brNavy, 1484, 354)

# Row 2: Windows Icons (Desktop, Taskbar, Tray, Installer, Uninstaller)
$g.FillRectangle($brCard, 64, 536, 1792, 230); $g.DrawRectangle($penBorder, 64, 536, 1792, 230)
$g.DrawString('WINDOWS SYSTEM ICONS (MULTI-RESOLUTION ICO — 16px TO 256px)', $fLabel, $brSlate, 88, 556)
Draw-CoreVeyXSymbol -g $g -x 110 -y 606 -size 96 -Variant 'Primary'
$g.DrawString('Desktop (96px)', $fMono, $brSlate, 94, 718)
Draw-CoreVeyXSymbol -g $g -x 370 -y 630 -size 48 -Variant 'Primary'
$g.DrawString('Taskbar (48px)', $fMono, $brSlate, 336, 718)
Draw-CoreVeyXSymbol -g $g -x 600 -y 642 -size 32 -Variant 'Primary'
$g.DrawString('Taskbar (32px)', $fMono, $brSlate, 560, 718)
Draw-CoreVeyXSymbol -g $g -x 820 -y 650 -size 16 -Variant 'Tray'
$g.DrawString('System Tray (16px)', $fMono, $brSlate, 760, 718)
Draw-CoreVeyXSymbol -g $g -x 1090 -y 606 -size 96 -Variant 'Installer'
$g.DrawString('Installer Icon', $fMono, $brSlate, 1080, 718)
Draw-CoreVeyXSymbol -g $g -x 1390 -y 606 -size 96 -Variant 'Uninstaller'
$g.DrawString('Uninstaller Icon', $fMono, $brSlate, 1372, 718)

# Row 3: Official Color Palette Swatches
$g.FillRectangle($brCard, 64, 800, 1792, 220); $g.DrawRectangle($penBorder, 64, 800, 1792, 220)
$g.DrawString('OFFICIAL COREVEY X COLOR PALETTE', $fLabel, $brSlate, 88, 820)
$swatches = @(
    @('Midnight Navy', '#0B1120', 11, 17, 32),
    @('Nav Surface', '#0F172A', 15, 23, 42),
    @('Card Surface', '#141E30', 20, 30, 48),
    @('Electric Cyan', '#00D4FF', 0, 212, 255),
    @('Royal Blue', '#2563EB', 37, 99, 235),
    @('Arctic White', '#F8FAFC', 248, 250, 252),
    @('Slate Grey', '#94A3B8', 148, 163, 184),
    @('Healthy', '#22C55E', 34, 197, 94),
    @('Warning', '#F59E0B', 245, 158, 11),
    @('Critical', '#EF4444', 239, 68, 68)
)
$sx = 88
foreach ($sw in $swatches) {
    $sb = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, $sw[2], $sw[3], $sw[4]))
    $g.FillRectangle($sb, $sx, 862, 156, 84)
    $g.DrawRectangle($penBorder, $sx, 862, 156, 84)
    $sb.Dispose()
    $g.DrawString($sw[0], $fMono, $brWhite, $sx, 954)
    $g.DrawString($sw[1], $fMono, $brSlate, $sx, 976)
    $sx += 174
}

$sheet.Save((Join-Path $brandDir 'CoreVeyX-Brand-Preview-Sheet.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $sheet.Dispose()

Write-Output 'BRAND_ASSETS_GENERATED=True'
Get-ChildItem $brandDir -Recurse -File | Measure-Object | ForEach-Object { Write-Output "TotalBrandFiles=$($_.Count)" }
