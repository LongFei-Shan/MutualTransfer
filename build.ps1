$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$env:DOTNET_CLI_HOME = "$PWD\.build"
$env:NUGET_PACKAGES = "$PWD\.build\packages"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (-not (Test-Path app.ico)) {
    Add-Type -AssemblyName System.Drawing
    $writer = [IO.BinaryWriter]::new([IO.File]::Create("$PWD\app.ico"))
    $sizes = @(16,24,32,48,64,128,256)
    $offset = 6+16*$sizes.Count
    $writer.Write([byte[]]@(0,0,1,0,$sizes.Count,0))
    $data = [IO.MemoryStream]::new()
    foreach ($size in $sizes) {
        $bmp = [Drawing.Bitmap]::new($size,$size)
        $g = [Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $g.ScaleTransform($size/64,$size/64)
        $shape = [Drawing.Drawing2D.GraphicsPath]::new()
        $shape.AddArc(1,1,30,30,180,90)
        $shape.AddArc(33,1,30,30,270,90)
        $shape.AddArc(33,33,30,30,0,90)
        $shape.AddArc(1,33,30,30,90,90)
        $shape.CloseFigure()
        $brush = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Rectangle]::new(0,0,64,64),[Drawing.Color]::FromArgb(61,188,255),[Drawing.Color]::FromArgb(19,88,225),55)
        $g.FillPath($brush,$shape)
        $pen = [Drawing.Pen]::new([Drawing.Color]::White,5)
        $pen.StartCap = $pen.EndCap = 'Round'
        $pen.LineJoin = 'Round'
        $g.DrawLines($pen,[Drawing.Point[]]@([Drawing.Point]::new(14,24),[Drawing.Point]::new(50,24),[Drawing.Point]::new(39,13)))
        $g.DrawLines($pen,[Drawing.Point[]]@([Drawing.Point]::new(50,40),[Drawing.Point]::new(14,40),[Drawing.Point]::new(25,51)))
        $png = [IO.MemoryStream]::new()
        $bmp.Save($png,[Drawing.Imaging.ImageFormat]::Png)
        $w = $size % 256
        $writer.Write([byte[]]@($w,$w,0,0,1,0,32,0))
        $writer.Write([int]$png.Length)
        $writer.Write([int]($offset+$data.Length))
        $png.WriteTo($data)
        $png.Dispose(); $pen.Dispose(); $g.Dispose(); $bmp.Dispose(); $shape.Dispose(); $brush.Dispose()
    }
    $writer.Write($data.ToArray())
    $writer.Dispose(); $data.Dispose()
}
dotnet publish Huchuan.csproj -c Release -o dist @args
exit $LASTEXITCODE
