param([string]$Out)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $Out -Force | Out-Null
Add-Type -AssemblyName System.Drawing

# ---- wizard big image 164x314 ----
$w = 164; $h = 314
$bmp = New-Object System.Drawing.Bitmap($w, $h)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
$rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
$grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, [System.Drawing.Color]::FromArgb(18, 22, 34), [System.Drawing.Color]::FromArgb(40, 52, 84), 90)
$g.FillRectangle($grad, $rect)

# logo block
$logoRect = New-Object System.Drawing.Rectangle(22, 60, 120, 120)
$logoBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($logoRect, [System.Drawing.Color]::FromArgb(64, 132, 255), [System.Drawing.Color]::FromArgb(120, 200, 255), 45)
$g.FillEllipse($logoBrush, $logoRect)

$fontM = New-Object System.Drawing.Font('Segoe UI', 64, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$white = [System.Drawing.Brushes]::White
$sf = New-Object System.Drawing.StringFormat
$sf.Alignment = [System.Drawing.StringAlignment]::Center
$sf.LineAlignment = [System.Drawing.StringAlignment]::Center
$g.DrawString('M', $fontM, $white, (New-Object System.Drawing.RectangleF(22, 60, 120, 120)), $sf)

$fontTitle = New-Object System.Drawing.Font('Segoe UI', 15, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$fontSub = New-Object System.Drawing.Font('Segoe UI', 11, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$g.DrawString('Moonlight V+', $fontTitle, $white, 22, 200)
$g.DrawString('for PC', $fontSub, (New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(180, 200, 225))), 22, 222)
$g.DrawString('Game Streaming', (New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)), (New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(130, 150, 180))), 22, 248)

$g.Dispose()
$bmp.Save((Join-Path $Out 'wizard-big.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
$bmp.Dispose()

# ---- wizard small image 55x55 ----
$bmp2 = New-Object System.Drawing.Bitmap(55, 55)
$g2 = [System.Drawing.Graphics]::FromImage($bmp2)
$g2.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
$g2.Clear([System.Drawing.Color]::FromArgb(18, 22, 34))
$g2.FillEllipse((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(64, 132, 255))), 4, 4, 47, 47)
$fontM2 = New-Object System.Drawing.Font('Segoe UI', 30, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$g2.DrawString('M', $fontM2, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF(4, 4, 47, 47)), $sf)
$g2.Dispose()
$bmp2.Save((Join-Path $Out 'wizard-small.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
$bmp2.Dispose()

# ---- app icon 256x256 ----
$bmp3 = New-Object System.Drawing.Bitmap(256, 256)
$g3 = [System.Drawing.Graphics]::FromImage($bmp3)
$g3.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
$g3.Clear([System.Drawing.Color]::Transparent)
$g3.FillEllipse((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(64, 132, 255))), 8, 8, 240, 240)
$fontIco = New-Object System.Drawing.Font('Segoe UI', 160, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$g3.DrawString('M', $fontIco, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF(8, 8, 240, 240)), $sf)
$hIcon = $bmp3.GetHicon()
$icon = [System.Drawing.Icon]::FromHandle($hIcon)
$fs = [System.IO.File]::Create((Join-Path $Out 'app.ico'))
$icon.Save($fs)
$fs.Close()
$g3.Dispose()
$bmp3.Dispose()

Write-Output 'assets ready'
Get-ChildItem $Out | ForEach-Object { Write-Output ('  ' + $_.Name + '  ' + $_.Length) }
