$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$icon=[Drawing.Icon]::new("$PWD\app.ico",128,128)
foreach($name in 'dialog','banner'){
    $h=if ($name -eq 'dialog'){312}else{58}
    $image=[Drawing.Bitmap]::new(986,(2*$h),[Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g=[Drawing.Graphics]::FromImage($image)
    $g.SmoothingMode='AntiAlias'
    $g.Clear([Drawing.Color]::White)
    $g.ScaleTransform(2,2)
    if ($name -eq 'dialog'){
        $panel=[Drawing.Rectangle]::new(0,0,158,312)
        $brush=[Drawing.Drawing2D.LinearGradientBrush]::new($panel,[Drawing.Color]::FromArgb(28,143,253),[Drawing.Color]::FromArgb(24,65,180),75)
        $g.FillRectangle($brush,$panel)
        $g.SetClip($panel)
        $ring=[Drawing.Pen]::new([Drawing.Color]::FromArgb(48,255,255,255),1)
        foreach ($radius in 52,74,96,118,140,162){
            $g.DrawEllipse($ring,79-$radius,142-$radius,2*$radius,2*$radius)
        }
        foreach ($dot in @(@(31,86),@(117,217),@(87,46),@(19,243))){
            $g.FillEllipse([Drawing.Brushes]::White,$dot[0],$dot[1],4,4)
        }
        $g.FillEllipse([Drawing.Brushes]::White,38,101,82,82)
        $pen=[Drawing.Pen]::new([Drawing.Color]::FromArgb(26,108,230),5)
        $pen.StartCap=$pen.EndCap='Round'
        $pen.LineJoin='Round'
        $g.DrawLines($pen,[Drawing.Point[]]@([Drawing.Point]::new(58,133),[Drawing.Point]::new(100,133),[Drawing.Point]::new(88,121)))
        $g.DrawLines($pen,[Drawing.Point[]]@([Drawing.Point]::new(100,151),[Drawing.Point]::new(58,151),[Drawing.Point]::new(70,163)))
        $ring.Dispose();$pen.Dispose();$brush.Dispose()
    }else{
        $g.DrawIcon($icon,[Drawing.Rectangle]::new(441,9,39,39))
    }
    $image.Save("$PWD\.build\$name.bmp",[Drawing.Imaging.ImageFormat]::Bmp)
    $g.Dispose();$image.Dispose()
}
$icon.Dispose()
