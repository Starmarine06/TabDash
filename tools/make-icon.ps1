# Draws assets\icon.ico: a tablet outline holding three level bars, one in the accent colour.
Add-Type -AssemblyName System.Drawing
$root = Split-Path (Split-Path $MyInvocation.MyCommand.Path)
New-Item -ItemType Directory -Force "$root\assets" | Out-Null

function New-Round([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

$images = foreach ($size in 16, 24, 32, 48, 64, 128, 256) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.ScaleTransform($size / 256.0, $size / 256.0)
    $black = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::Black)
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(242, 242, 242))
    $accent = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 90, 54))
    $g.FillPath($black, (New-Round 4 4 248 248 56))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(242, 242, 242)), 14
    $g.DrawPath($pen, (New-Round 36 56 184 144 20))
    $g.FillRectangle($white, 68, 128, 30, 44)
    $g.FillRectangle($accent, 113, 86, 30, 86)
    $g.FillRectangle($white, 158, 108, 30, 64)
    $g.Dispose()
    $stream = New-Object IO.MemoryStream
    $bmp.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($size -eq 256) { $bmp.Save("$root\assets\icon.png") }
    , @($size, $stream.ToArray())
}

# ICO container holding PNG images
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($image in $images) {
    $size = $image[0]; $bytes = $image[1]
    $w.Write([byte]($size % 256)); $w.Write([byte]($size % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$bytes.Length); $w.Write([uint32]$offset)
    $offset += $bytes.Length
}
foreach ($image in $images) { $w.Write([byte[]]$image[1]) }
[IO.File]::WriteAllBytes("$root\assets\icon.ico", $out.ToArray())
"Wrote $root\assets\icon.ico"
