param(
    [switch]$Restart,
    [switch]$Stop
)

$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$Launcher = Join-Path $ProjectRoot "levantar_windows.ps1"

$argsList = @("-ExecutionPolicy", "Bypass", "-File", $Launcher, "-DbOnly")
if ($Restart) {
    $argsList += "-Restart"
}
if ($Stop) {
    $argsList += "-Stop"
}

& powershell @argsList
