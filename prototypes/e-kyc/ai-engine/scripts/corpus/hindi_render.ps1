# Renders Devanagari strings to transparent PNGs with GDI+ (Uniscribe shaping). Pillow here has no raqm, so it
# cannot shape Devanagari correctly. Usage: powershell -File hindi_render.ps1 <jobs.json> <out_dir>
param([string]$Jobs, [string]$OutDir)
Add-Type -AssemblyName System.Drawing
$items = Get-Content -Raw -Encoding UTF8 $Jobs | ConvertFrom-Json
New-Item -ItemType Directory -Force $OutDir | Out-Null
foreach ($it in $items) {
  $font = New-Object System.Drawing.Font("Nirmala UI", [single]$it.size, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
  $probe = New-Object System.Drawing.Bitmap 10, 10
  $g0 = [System.Drawing.Graphics]::FromImage($probe)
  $sz = $g0.MeasureString($it.text, $font)
  $w = [int][math]::Ceiling($sz.Width) + 8; $h = [int][math]::Ceiling($sz.Height) + 4
  $bmp = New-Object System.Drawing.Bitmap $w, $h
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.Clear([System.Drawing.Color]::Transparent)
  $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
  $g.DrawString($it.text, $font, [System.Drawing.Brushes]::Black, 2, 0)
  $bmp.Save((Join-Path $OutDir ($it.id + ".png")), [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose(); $g0.Dispose(); $probe.Dispose(); $font.Dispose()
}
