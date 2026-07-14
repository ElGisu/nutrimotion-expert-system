param(
    [switch]$Restart,
    [switch]$Stop,
    [switch]$NoBrowser,
    [switch]$DbOnly
)

$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$WebDir = Join-Path $ProjectRoot "src\SistemaExperto.Web"
$WebCsproj = Join-Path $WebDir "SistemaExperto.Web.csproj"
$Url = if ($env:URL) { $env:URL } else { "http://localhost:5114" }
$Port = ([Uri]$Url).Port
$DbPort = if ($env:DB_PORT) { [int]$env:DB_PORT } else { 3307 }
$DbName = if ($env:DB_NAME) { $env:DB_NAME } else { "sistema_experto" }
$EnvFile = Join-Path $ProjectRoot ".env"
$RunDir = Join-Path $ProjectRoot ".run"
$DataDir = Join-Path $ProjectRoot ".data"
$MariaDbDataDir = Join-Path $DataDir "mariadb-windows"
$MariaDbVersion = if ($env:MARIADB_VERSION) { $env:MARIADB_VERSION } else { "11.4.5" }
$MariaDbUrl = if ($env:MARIADB_URL) { $env:MARIADB_URL } else { "https://archive.mariadb.org/mariadb-$MariaDbVersion/winx64-packages/mariadb-$MariaDbVersion-winx64.zip" }
$MariaDbRoot = Join-Path $ProjectRoot ".runtime\windows-mariadb-$MariaDbVersion"
$DotnetRootLocal = Join-Path $ProjectRoot ".runtime\windows-dotnet-sdk10"
$DotnetInstallScript = Join-Path $RunDir "dotnet-install.ps1"
$AppPidFile = Join-Path $RunDir "sistema-experto-windows.pid"
$DbPidFile = Join-Path $RunDir "mariadb-windows.pid"
$AppLogFile = Join-Path $RunDir "sistema-experto-windows.log"
$AppErrFile = Join-Path $RunDir "sistema-experto-windows.err.log"
$DbLogFile = Join-Path $RunDir "mariadb-windows.log"
$DbErrFile = Join-Path $RunDir "mariadb-windows.err.log"
$VcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe"
$VcRedistInstaller = Join-Path $RunDir "vc_redist.x64.exe"

function Write-Log {
    param([string]$Message)
    Write-Host "[SistemaExperto Windows] $Message"
}

function Test-VcRedistX64Installed {
    $paths = @(
        "HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"
    )

    foreach ($path in $paths) {
        try {
            $runtime = Get-ItemProperty -Path $path -ErrorAction Stop
            if ($runtime.Installed -eq 1) {
                return $true
            }
        }
        catch {
        }
    }

    return $false
}

function Install-VcRedistIfMissing {
    if (Test-VcRedistX64Installed) {
        return
    }

    Write-Log "Falta Microsoft Visual C++ Runtime x64. Descargando e instalando..."
    New-Item -ItemType Directory -Force -Path $RunDir | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $VcRedistUrl -OutFile $VcRedistInstaller

    $process = Start-Process `
        -FilePath $VcRedistInstaller `
        -ArgumentList @("/install", "/quiet", "/norestart") `
        -Wait `
        -PassThru

    if ($process.ExitCode -ne 0 -and $process.ExitCode -ne 3010) {
        throw "No se pudo instalar Microsoft Visual C++ Runtime x64. Codigo: $($process.ExitCode)"
    }

    Write-Log "Microsoft Visual C++ Runtime x64 listo."
}

function Import-DotEnv {
    if (Test-Path $EnvFile) {
        Get-Content $EnvFile | ForEach-Object {
            $line = $_.Trim()
            if (-not $line -or $line.StartsWith("#") -or -not $line.Contains("=")) {
                return
            }
            $parts = $line.Split("=", 2)
            $name = $parts[0].Trim()
            $value = $parts[1].Trim().Trim('"').Trim("'")
            if ($name) {
                [Environment]::SetEnvironmentVariable($name, $value, "Process")
            }
        }
        Write-Log "Variables cargadas desde .env"
    }
    else {
        Write-Log "No encontre .env. La IA usara modo local hasta que existan las claves de IA."
    }

    if (-not $env:ASPNETCORE_ENVIRONMENT) {
        $env:ASPNETCORE_ENVIRONMENT = "Production"
    }
    if (-not $env:MARIADB_CONNECTION) {
        $env:MARIADB_CONNECTION = "Server=127.0.0.1;Port=$DbPort;Database=$DbName;User ID=root;Password=;SslMode=Disabled;Connection Timeout=10;Default Command Timeout=30;Allow User Variables=True;"
    }
}

function Test-ProcessId {
    param([string]$PidText)
    if (-not $PidText) { return $false }
    try {
        Get-Process -Id ([int]$PidText) -ErrorAction Stop | Out-Null
        return $true
    }
    catch {
        return $false
    }
}

function Stop-PidFile {
    param([string]$Path, [string]$Label)
    if (Test-Path $Path) {
        $pidText = (Get-Content $Path -ErrorAction SilentlyContinue | Select-Object -First 1)
        if (Test-ProcessId $pidText) {
            Write-Log "Deteniendo $Label (PID $pidText)..."
            Stop-Process -Id ([int]$pidText) -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 500
        }
        Remove-Item $Path -Force -ErrorAction SilentlyContinue
    }
}

function Stop-Port {
    param([int]$TargetPort)
    $listeners = Get-NetTCPConnection -LocalPort $TargetPort -State Listen -ErrorAction SilentlyContinue
    foreach ($listener in $listeners) {
        if ($listener.OwningProcess -and $listener.OwningProcess -ne 0) {
            Write-Log "Liberando puerto $TargetPort (PID $($listener.OwningProcess))..."
            Stop-Process -Id $listener.OwningProcess -Force -ErrorAction SilentlyContinue
        }
    }
}

function Stop-All {
    Stop-PidFile $AppPidFile "servidor web"
    Stop-Port $Port
    Stop-PidFile $DbPidFile "MariaDB"
    Stop-Port $DbPort
}

function Stop-AppOnly {
    Stop-PidFile $AppPidFile "servidor web"
    Stop-Port $Port
}

function Stop-DatabaseOnly {
    Stop-PidFile $DbPidFile "MariaDB"
    Stop-Port $DbPort
}

function Test-SystemDotnetHasSdk {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { return $false }
    $sdks = & dotnet --list-sdks 2>$null
    return ($sdks | Select-String -Pattern "^10\." -Quiet)
}

function Test-LocalDotnetHasSdk {
    $localDotnet = Join-Path $DotnetRootLocal "dotnet.exe"
    if (-not (Test-Path $localDotnet)) { return $false }
    $sdks = & $localDotnet --list-sdks 2>$null
    return ($sdks | Select-String -Pattern "^10\." -Quiet)
}

function Install-LocalDotnetSdk {
    if (Test-LocalDotnetHasSdk) { return }
    Write-Log "Descargando/preparando SDK .NET 10 en $DotnetRootLocal..."
    New-Item -ItemType Directory -Force -Path $RunDir, $DotnetRootLocal | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri "https://dot.net/v1/dotnet-install.ps1" -OutFile $DotnetInstallScript
    & powershell -NoProfile -ExecutionPolicy Bypass -File $DotnetInstallScript -Channel 10.0 -InstallDir $DotnetRootLocal -NoPath
    if (-not (Test-LocalDotnetHasSdk)) {
        throw "No se pudo preparar el SDK .NET 10."
    }
}

function Get-DotnetCommand {
    if (Test-SystemDotnetHasSdk) { return "dotnet" }
    Install-LocalDotnetSdk
    return (Join-Path $DotnetRootLocal "dotnet.exe")
}

function Get-MariaDbHome {
    if (-not (Test-Path $MariaDbRoot)) { return $null }
    $daemon = Get-ChildItem -Path $MariaDbRoot -Recurse -File -Filter "mariadbd.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $daemon) {
        $daemon = Get-ChildItem -Path $MariaDbRoot -Recurse -File -Filter "mysqld.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    }
    if (-not $daemon) { return $null }
    return (Split-Path -Parent (Split-Path -Parent $daemon.FullName))
}

function Install-LocalMariaDb {
    $home = Get-MariaDbHome
    if ($home) { return $home }

    Write-Log "Descargando MariaDB portable $MariaDbVersion para Windows..."
    New-Item -ItemType Directory -Force -Path $RunDir | Out-Null
    if (Test-Path $MariaDbRoot) {
        Remove-Item $MariaDbRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $MariaDbRoot | Out-Null
    $zipPath = Join-Path $RunDir "mariadb-$MariaDbVersion-windows.zip"

    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $MariaDbUrl -OutFile $zipPath
    Expand-Archive -Path $zipPath -DestinationPath $MariaDbRoot -Force

    $home = Get-MariaDbHome
    if (-not $home) {
        throw "No pude encontrar mariadbd.exe despues de extraer MariaDB."
    }
    return $home
}

function Test-MariaDbReady {
    param([string]$Home)
    $admin = Join-Path $Home "bin\mariadb-admin.exe"
    if (-not (Test-Path $admin)) {
        $admin = Join-Path $Home "bin\mysqladmin.exe"
    }
    if (-not (Test-Path $admin)) { return $false }

    try {
        & $admin --protocol=tcp --host=127.0.0.1 --port=$DbPort --user=root ping 2>$null | Out-Null
        return $LASTEXITCODE -eq 0
    }
    catch {
        return $false
    }
}

function Initialize-MariaDbData {
    param([string]$Home)
    if (Test-Path (Join-Path $MariaDbDataDir "mysql")) { return }

    Write-Log "Inicializando base portable en .data\mariadb-windows..."
    New-Item -ItemType Directory -Force -Path $MariaDbDataDir | Out-Null

    $installDb = Join-Path $Home "bin\mariadb-install-db.exe"
    if (-not (Test-Path $installDb)) {
        $installDb = Join-Path $Home "bin\mysql_install_db.exe"
    }

    if (Test-Path $installDb) {
        & $installDb "--basedir=$Home" "--datadir=$MariaDbDataDir" "--auth-root-authentication-method=normal" "--skip-test-db"
        if ($LASTEXITCODE -ne 0) {
            throw "mariadb-install-db fallo."
        }
        return
    }

    $daemon = Join-Path $Home "bin\mariadbd.exe"
    if (-not (Test-Path $daemon)) {
        $daemon = Join-Path $Home "bin\mysqld.exe"
    }
    & $daemon "--no-defaults" "--initialize-insecure" "--basedir=$Home" "--datadir=$MariaDbDataDir"
    if ($LASTEXITCODE -ne 0) {
        throw "No pude inicializar MariaDB."
    }
}

function Start-MariaDb {
    New-Item -ItemType Directory -Force -Path $RunDir, $DataDir | Out-Null

    Install-VcRedistIfMissing
    $home = Install-LocalMariaDb
    if (Test-Path $DbPidFile) {
        $pidText = (Get-Content $DbPidFile -ErrorAction SilentlyContinue | Select-Object -First 1)
        if ((Test-ProcessId $pidText) -and (Test-MariaDbReady $home)) {
            Write-Log "MariaDB ya esta corriendo (PID $pidText)."
            return
        }
    }

    if (Test-MariaDbReady $home) {
        Write-Log "Ya hay MariaDB respondiendo en 127.0.0.1:$DbPort."
        return
    }

    Initialize-MariaDbData $home

    $daemon = Join-Path $home "bin\mariadbd.exe"
    if (-not (Test-Path $daemon)) {
        $daemon = Join-Path $home "bin\mysqld.exe"
    }

    Write-Log "Levantando MariaDB portable en 127.0.0.1:$DbPort..."
    $process = Start-Process `
        -FilePath $daemon `
        -ArgumentList @(
            "--no-defaults",
            "--basedir=$home",
            "--datadir=$MariaDbDataDir",
            "--port=$DbPort",
            "--bind-address=127.0.0.1",
            "--log-error=$DbErrFile",
            "--console"
        ) `
        -WindowStyle Hidden `
        -RedirectStandardOutput $DbLogFile `
        -RedirectStandardError $DbErrFile `
        -PassThru

    Set-Content -Path $DbPidFile -Value $process.Id
    for ($i = 0; $i -lt 80; $i++) {
        if (Test-MariaDbReady $home) {
            Write-Log "MariaDB listo."
            return
        }
        Start-Sleep -Milliseconds 500
    }

    if (Test-Path $DbLogFile) { Get-Content $DbLogFile -Tail 60 }
    if (Test-Path $DbErrFile) { Get-Content $DbErrFile -Tail 60 }
    throw "MariaDB no respondio a tiempo."
}

function Assert-MariaDbReady {
    $home = Get-MariaDbHome
    if ($home -and (Test-MariaDbReady $home)) {
        return
    }

    Write-Log "MariaDB no esta levantada en 127.0.0.1:$DbPort."
    Write-Log "Primero ejecuta: powershell -ExecutionPolicy Bypass -File .\levantar_base_windows.ps1"
    throw "MariaDB no esta lista."
}

function Build-Project {
    param([string]$Dotnet)
    Write-Log "Restaurando y compilando proyecto..."
    if ($Dotnet -ne "dotnet") {
        $env:DOTNET_ROOT = $DotnetRootLocal
    }
    & $Dotnet restore $WebCsproj | Out-Null
    & $Dotnet build $WebCsproj -c Debug --no-restore | Out-Null
}

function Test-ServerReady {
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $Url -Method Get -TimeoutSec 2 | Out-Null
        return $true
    }
    catch {
        return $false
    }
}

function Wait-ForServer {
    for ($i = 0; $i -lt 80; $i++) {
        if (Test-ServerReady) { return }
        Start-Sleep -Milliseconds 500
    }
    if (Test-Path $AppLogFile) { Get-Content $AppLogFile -Tail 60 }
    if (Test-Path $AppErrFile) { Get-Content $AppErrFile -Tail 60 }
    throw "La app no respondio a tiempo."
}

function Open-Browser {
    if ($NoBrowser) { return }
    $braveCandidates = @(
        "brave.exe",
        "$env:ProgramFiles\BraveSoftware\Brave-Browser\Application\brave.exe",
        "${env:ProgramFiles(x86)}\BraveSoftware\Brave-Browser\Application\brave.exe",
        "$env:LocalAppData\BraveSoftware\Brave-Browser\Application\brave.exe"
    )

    foreach ($candidate in $braveCandidates) {
        $command = Get-Command $candidate -ErrorAction SilentlyContinue
        if ($command) {
            Start-Process $command.Source $Url
            Write-Log "Brave abierto en $Url"
            return
        }
        if ($candidate -and (Test-Path $candidate)) {
            Start-Process $candidate $Url
            Write-Log "Brave abierto en $Url"
            return
        }
    }

    Start-Process $Url
    Write-Log "Navegador abierto en $Url"
}

function Start-App {
    New-Item -ItemType Directory -Force -Path $RunDir | Out-Null

    if (Test-Path $AppPidFile) {
        $pidText = (Get-Content $AppPidFile -ErrorAction SilentlyContinue | Select-Object -First 1)
        if (Test-ProcessId $pidText) {
            Write-Log "La app ya esta corriendo (PID $pidText)."
            Open-Browser
            return
        }
    }

    if (Test-ServerReady) {
        Write-Log "Ya hay una app respondiendo en $Url."
        Open-Browser
        return
    }

    $dotnet = Get-DotnetCommand
    Build-Project $dotnet

    Write-Log "Levantando app en $Url..."
    if ($dotnet -ne "dotnet") {
        $env:DOTNET_ROOT = $DotnetRootLocal
    }

    $process = Start-Process `
        -FilePath $dotnet `
        -ArgumentList @("bin\Debug\net10.0\SistemaExperto.Web.dll", "--urls", $Url) `
        -WorkingDirectory $WebDir `
        -WindowStyle Hidden `
        -RedirectStandardOutput $AppLogFile `
        -RedirectStandardError $AppErrFile `
        -PassThru

    Set-Content -Path $AppPidFile -Value $process.Id
    Wait-ForServer
    Write-Log "App lista (PID $($process.Id))."

    if ($env:MINIMAX_API_KEY) {
        $model = if ($env:MINIMAX_MODEL) { $env:MINIMAX_MODEL } else { "MiniMax-M2.7" }
        Write-Log "MiniMax activo con modelo $model."
    }
    else {
        Write-Log "MiniMax no configurado."
    }

    if ($env:OPENAI_API_KEY) {
        $recipeModel = if ($env:OPENAI_MODEL) { $env:OPENAI_MODEL } else { "gpt-5.4-mini" }
        Write-Log "OpenAI activo para recetas y listas de compra con modelo $recipeModel."
    }
    else {
        Write-Log "OpenAI no configurado para recetas/listas."
    }

    Open-Browser
}

if ($Stop) {
    if ($DbOnly) {
        Stop-DatabaseOnly
    }
    else {
        Stop-AppOnly
    }
    Write-Log "Listo."
    exit 0
}

if ($Restart) {
    if ($DbOnly) {
        Stop-DatabaseOnly
    }
    else {
        Stop-AppOnly
    }
}

Import-DotEnv
if ($DbOnly) {
    Start-MariaDb
    Write-Log "OK: base de datos MariaDB lista en 127.0.0.1:$DbPort"
}
else {
    Assert-MariaDbReady
    Start-App
}
