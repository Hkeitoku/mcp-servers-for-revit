$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$tileWidth = 220
$tileHeight = 220
$gap = 12
$sheetWidth = ($tileWidth + $gap) * 6 + $gap
$sheetHeight = $tileHeight + $gap

$images = for ($i = 0; $i -lt 6; $i++) {
    $path = Join-Path $root "frame-$i.png"
    $base64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($path))
    [pscustomobject]@{ Base64 = $base64; X = $gap + $i * ($tileWidth + $gap) }
}

$svg = [Text.StringBuilder]::new()
[void]$svg.AppendLine("<svg xmlns=`"http://www.w3.org/2000/svg`" width=`"$sheetWidth`" height=`"$sheetHeight`" viewBox=`"0 0 $sheetWidth $sheetHeight`">")
[void]$svg.AppendLine('<title>Revit MCP agent animation frames</title>')
[void]$svg.AppendLine("<rect width=`"$sheetWidth`" height=`"$sheetHeight`" fill=`"#0d0e11`"/>")
for ($i = 0; $i -lt 6; $i++) {
    $x = $images[$i].X
    [void]$svg.AppendLine("<rect x=`"$x`" y=`"$gap`" width=`"$tileWidth`" height=`"$tileHeight`" rx=`"7`" fill=`"#0d0e11`" stroke=`"#464a54`" stroke-width=`"2`"/>")
    [void]$svg.AppendLine("<image href=`"data:image/png;base64,$($images[$i].Base64)`" x=`"$x`" y=`"$gap`" width=`"$tileWidth`" height=`"$tileHeight`" preserveAspectRatio=`"xMidYMid meet`"/>")
    [void]$svg.AppendLine("<text x=`"$($x + 8)`" y=`"$($gap + 22)`" font-family=`"Arial, sans-serif`" font-size=`"14`" fill=`"#ffffff`">$($i + 1)</text>")
}
[void]$svg.AppendLine('</svg>')
[IO.File]::WriteAllText((Join-Path $root 'boxed-contact-sheet.svg'), $svg.ToString(), [Text.UTF8Encoding]::new($false))
