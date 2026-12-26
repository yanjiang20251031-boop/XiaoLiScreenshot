$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src = Join-Path $root 'XiaoLiScreenshot.cs'

# 1) Copy the C# source to a temp file as UTF-8 with BOM so csc reads Chinese
#    strings correctly, without modifying the tracked source file
$code = [IO.File]::ReadAllText($src, (New-Object System.Text.UTF8Encoding($false)))
$srcBom = Join-Path ([IO.Path]::GetTempPath()) 'XiaoLiScreenshot.build.cs'
[IO.File]::WriteAllText($srcBom, $code, (New-Object System.Text.UTF8Encoding($true)))

# 2) Generate app.ico (PNG-in-ICO container, works on Vista+)
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap 256,256
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias

$blue = [System.Drawing.Color]::FromArgb(255,36,110,240)
$bgBrush = New-Object System.Drawing.SolidBrush($blue)
$whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)

$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$d = 56
$path.AddArc(8,8,$d,$d,180,90)
$path.AddArc((248-$d),8,$d,$d,270,90)
$path.AddArc((248-$d),(248-$d),$d,$d,0,90)
$path.AddArc(8,(248-$d),$d,$d,90,90)
$path.CloseFigure()
$g.FillPath($bgBrush, $path)

$g.FillRectangle($whiteBrush, 44, 102, 168, 94)   # camera body
$g.FillRectangle($whiteBrush, 86, 80, 84, 30)     # viewfinder bump
$g.FillEllipse($bgBrush, 103, 124, 50, 50)        # lens
$g.FillEllipse($whiteBrush, 121, 142, 14, 14)     # lens highlight

$ms = New-Object System.IO.MemoryStream
$bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
$png = $ms.ToArray()

$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ico
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]1)
$bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([byte]0)
$bw.Write([uint16]1); $bw.Write([uint16]32)
$bw.Write([uint32]$png.Length); $bw.Write([uint32]22)
$bw.Write($png); $bw.Flush()
[IO.File]::WriteAllBytes((Join-Path $root 'app.ico'), $ico.ToArray())
$bw.Dispose(); $ico.Dispose(); $ms.Dispose(); $g.Dispose(); $bmp.Dispose()

# 3) Compile with the .NET Framework compiler that ships with Windows
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'csc.exe not found' }

& $csc '/nologo' '/target:winexe' '/optimize+' '/platform:anycpu' `
    ('/win32icon:' + (Join-Path $root 'app.ico')) `
    ('/out:' + (Join-Path $root 'XiaoLiScreenshot.exe')) `
    '/r:System.dll' '/r:System.Drawing.dll' '/r:System.Windows.Forms.dll' `
    $srcBom
if ($LASTEXITCODE -ne 0) { throw "compile failed with exit code $LASTEXITCODE" }
Write-Host ("BUILD OK -> " + (Join-Path $root 'XiaoLiScreenshot.exe'))

Remove-Item $srcBom -ErrorAction SilentlyContinue
