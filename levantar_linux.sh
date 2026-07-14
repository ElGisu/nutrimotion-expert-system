#!/usr/bin/env bash
set -Eeuo pipefail

PROJECT_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEB_DIR="$PROJECT_ROOT/src/SistemaExperto.Web"
WEB_CSPROJ="$WEB_DIR/SistemaExperto.Web.csproj"
URL="${URL:-http://localhost:5114}"
PORT="${PORT:-5114}"
DB_PORT="${DB_PORT:-3307}"
DB_NAME="${DB_NAME:-sistema_experto}"
ENV_FILE="$PROJECT_ROOT/.env"
RUN_DIR="$PROJECT_ROOT/.run"
DATA_DIR="$PROJECT_ROOT/.data"
MARIADB_DATA_DIR="$DATA_DIR/mariadb-linux"
MARIADB_VERSION="${MARIADB_VERSION:-11.4.5}"
MARIADB_URL="${MARIADB_URL:-https://archive.mariadb.org/mariadb-${MARIADB_VERSION}/bintar-linux-systemd-x86_64/mariadb-${MARIADB_VERSION}-linux-systemd-x86_64.tar.gz}"
MARIADB_ROOT="${MARIADB_ROOT:-/tmp/sistema-experto-mariadb-${MARIADB_VERSION}}"
DOTNET_ROOT_LOCAL="${DOTNET_ROOT_LOCAL:-/tmp/sistema-experto-dotnet-sdk10}"
DOTNET_INSTALL_SCRIPT="${DOTNET_INSTALL_SCRIPT:-/tmp/sistema-experto-dotnet-install.sh}"
APP_PID_FILE="$RUN_DIR/sistema-experto-linux.pid"
DB_PID_FILE="$RUN_DIR/mariadb-linux.pid"
APP_LOG_FILE="$RUN_DIR/sistema-experto-linux.log"
APP_ERR_FILE="$RUN_DIR/sistema-experto-linux.err.log"
DB_LOG_FILE="$RUN_DIR/mariadb-linux.log"
DB_ERR_FILE="$RUN_DIR/mariadb-linux.err.log"
OPEN_BROWSER=1
DB_ONLY=0

log() {
  printf '[SistemaExperto Linux] %s\n' "$*" >&2
}

usage() {
  cat <<EOF
Uso:
  bash levantar_linux.sh              Levanta la app + Brave
  bash levantar_linux.sh --restart    Reinicia la app
  bash levantar_linux.sh --stop       Detiene la app
  bash levantar_linux.sh --no-browser Levanta sin abrir navegador

Base de datos:
  bash levantar_base_linux.sh         Levanta solo MariaDB y muestra OK
EOF
}

command_exists() {
  command -v "$1" >/dev/null 2>&1
}

run_as_root() {
  if [[ "${EUID:-$(id -u)}" == "0" ]]; then
    "$@"
  elif command_exists sudo; then
    sudo "$@"
  else
    log "Falta sudo para instalar dependencias del sistema."
    log "Instala curl, tar, gzip y ca-certificates, o ejecuta este script como root."
    exit 1
  fi
}

install_linux_packages() {
  if command_exists apt-get; then
    run_as_root apt-get update
    run_as_root apt-get install -y curl tar gzip ca-certificates
  elif command_exists dnf; then
    run_as_root dnf install -y curl tar gzip ca-certificates
  elif command_exists yum; then
    run_as_root yum install -y curl tar gzip ca-certificates
  elif command_exists pacman; then
    run_as_root pacman -Sy --noconfirm curl tar gzip ca-certificates
  elif command_exists apk; then
    run_as_root apk add --no-cache curl tar gzip ca-certificates
  else
    log "No reconozco el gestor de paquetes de este Linux."
    log "Instala curl, tar, gzip y ca-certificates manualmente."
    exit 1
  fi
}

ensure_database_dependencies() {
  local missing=0

  if ! command_exists curl && ! command_exists wget; then
    missing=1
  fi
  if ! command_exists tar; then
    missing=1
  fi
  if ! command_exists gzip; then
    missing=1
  fi

  if [[ "$missing" == "1" ]]; then
    log "Faltan herramientas para descargar/extraer MariaDB. Instalando dependencias..."
    install_linux_packages
  fi
}

is_running_pid() {
  local pid="${1:-}"
  [[ -n "$pid" ]] && kill -0 "$pid" >/dev/null 2>&1
}

download_file() {
  local url="$1"
  local output="$2"
  if command_exists curl; then
    curl -fL "$url" -o "$output"
  elif command_exists wget; then
    wget -O "$output" "$url"
  else
    log "Necesito curl o wget para descargar dependencias."
    exit 1
  fi
}

load_env() {
  if [[ -f "$ENV_FILE" ]]; then
    while IFS= read -r line || [[ -n "$line" ]]; do
      line="${line#"${line%%[![:space:]]*}"}"
      line="${line%"${line##*[![:space:]]}"}"
      [[ -z "$line" || "$line" == \#* || "$line" != *=* ]] && continue
      local name="${line%%=*}"
      local value="${line#*=}"
      name="${name%"${name##*[![:space:]]}"}"
      value="${value#"${value%%[![:space:]]*}"}"
      value="${value%\"}"
      value="${value#\"}"
      value="${value%\'}"
      value="${value#\'}"
      export "$name=$value"
    done < "$ENV_FILE"
    log "Variables cargadas desde .env"
  else
    log "No encontre .env. La IA usara modo local hasta que existan las claves de IA."
  fi

  export ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Production}"
  export MARIADB_CONNECTION="${MARIADB_CONNECTION:-Server=127.0.0.1;Port=${DB_PORT};Database=${DB_NAME};User ID=root;Password=;SslMode=Disabled;Connection Timeout=10;Default Command Timeout=30;Allow User Variables=True;}"
}

stop_pid_file() {
  local file="$1"
  local label="$2"
  if [[ -f "$file" ]]; then
    local pid
    pid="$(cat "$file" 2>/dev/null || true)"
    if is_running_pid "$pid"; then
      log "Deteniendo $label (PID $pid)..."
      kill "$pid" >/dev/null 2>&1 || true
      for _ in {1..40}; do
        is_running_pid "$pid" || break
        sleep 0.2
      done
    fi
    rm -f "$file"
  fi
}

stop_port() {
  local port="$1"
  if command_exists fuser && fuser "${port}/tcp" >/dev/null 2>&1; then
    log "Liberando puerto $port..."
    fuser -k "${port}/tcp" >/dev/null 2>&1 || true
    sleep 0.5
  elif command_exists lsof; then
    local pids
    pids="$(lsof -tiTCP:"$port" -sTCP:LISTEN 2>/dev/null || true)"
    if [[ -n "$pids" ]]; then
      log "Liberando puerto $port..."
      kill $pids >/dev/null 2>&1 || true
      sleep 0.5
    fi
  fi
}

stop_all() {
  stop_pid_file "$APP_PID_FILE" "servidor web"
  stop_port "$PORT"
  stop_pid_file "$DB_PID_FILE" "MariaDB"
  stop_port "$DB_PORT"
}

stop_app() {
  stop_pid_file "$APP_PID_FILE" "servidor web"
  stop_port "$PORT"
}

stop_database() {
  stop_pid_file "$DB_PID_FILE" "MariaDB"
  stop_port "$DB_PORT"
}

system_dotnet_has_sdk() {
  command_exists dotnet && dotnet --list-sdks 2>/dev/null | grep -q '^10\.'
}

local_dotnet_has_sdk() {
  [[ -x "$DOTNET_ROOT_LOCAL/dotnet" ]] && "$DOTNET_ROOT_LOCAL/dotnet" --list-sdks 2>/dev/null | grep -q '^10\.'
}

install_local_dotnet_sdk() {
  if local_dotnet_has_sdk; then
    return 0
  fi

  log "Descargando/preparando SDK .NET 10 en $DOTNET_ROOT_LOCAL..."
  mkdir -p "$DOTNET_ROOT_LOCAL"
  download_file "https://dot.net/v1/dotnet-install.sh" "$DOTNET_INSTALL_SCRIPT"
  chmod +x "$DOTNET_INSTALL_SCRIPT"
  bash "$DOTNET_INSTALL_SCRIPT" --channel 10.0 --install-dir "$DOTNET_ROOT_LOCAL" --no-path

  if ! local_dotnet_has_sdk; then
    log "No se pudo preparar el SDK .NET 10."
    exit 1
  fi
}

dotnet_cmd() {
  if system_dotnet_has_sdk; then
    printf 'dotnet'
  else
    install_local_dotnet_sdk >&2
    printf '%s/dotnet' "$DOTNET_ROOT_LOCAL"
  fi
}

mariadb_home() {
  find "$MARIADB_ROOT" -maxdepth 4 -type f \( -name mariadbd -o -name mysqld \) -printf '%h\n' 2>/dev/null | head -n 1 | xargs -r dirname
}

install_local_mariadb() {
  ensure_database_dependencies

  local home
  home="$(mariadb_home || true)"
  if [[ -n "$home" && -x "$home/bin/mariadbd" ]]; then
    printf '%s' "$home"
    return 0
  fi

  log "Descargando MariaDB portable $MARIADB_VERSION para Linux..."
  rm -rf "$MARIADB_ROOT"
  mkdir -p "$MARIADB_ROOT"
  local archive="/tmp/mariadb-${MARIADB_VERSION}-linux.tar.gz"
  download_file "$MARIADB_URL" "$archive"
  tar -xzf "$archive" -C "$MARIADB_ROOT"

  home="$(mariadb_home || true)"
  if [[ -z "$home" || ! -x "$home/bin/mariadbd" ]]; then
    log "No pude encontrar mariadbd despues de extraer MariaDB."
    exit 1
  fi

  printf '%s' "$home"
}

start_mariadb() {
  mkdir -p "$RUN_DIR" "$DATA_DIR"

  if [[ -f "$DB_PID_FILE" ]] && is_running_pid "$(cat "$DB_PID_FILE" 2>/dev/null || true)"; then
    log "MariaDB ya esta corriendo (PID $(cat "$DB_PID_FILE"))."
    return 0
  fi

  if command_exists mariadb-admin && mariadb-admin --protocol=tcp --host=127.0.0.1 --port="$DB_PORT" --user=root ping >/dev/null 2>&1; then
    log "Ya hay MariaDB respondiendo en 127.0.0.1:$DB_PORT."
    return 0
  fi

  local home
  home="$(install_local_mariadb)"
  local daemon="$home/bin/mariadbd"
  local admin="$home/bin/mariadb-admin"
  local install_db="$home/scripts/mariadb-install-db"
  local socket="/tmp/sistema-experto-mariadb-${DB_PORT}.sock"

  if [[ ! -d "$MARIADB_DATA_DIR/mysql" ]]; then
    log "Inicializando base portable en .data/mariadb-linux..."
    mkdir -p "$MARIADB_DATA_DIR"
    "$install_db" \
      --basedir="$home" \
      --datadir="$MARIADB_DATA_DIR" \
      --auth-root-authentication-method=normal \
      --skip-test-db >/dev/null
  fi

  log "Levantando MariaDB portable en 127.0.0.1:$DB_PORT..."
  nohup setsid "$daemon" \
    --no-defaults \
    --basedir="$home" \
    --datadir="$MARIADB_DATA_DIR" \
    --port="$DB_PORT" \
    --bind-address=127.0.0.1 \
    --socket="$socket" \
    --pid-file="$DB_PID_FILE" \
    --log-error="$DB_ERR_FILE" \
    --skip-networking=0 \
    --user="$(id -un)" \
    </dev/null >"$DB_LOG_FILE" 2>&1 &

  echo "$!" > "$DB_PID_FILE"
  for _ in {1..80}; do
    if "$admin" --protocol=tcp --host=127.0.0.1 --port="$DB_PORT" --user=root ping >/dev/null 2>&1; then
      log "MariaDB listo."
      return 0
    fi
    sleep 0.5
  done

  log "MariaDB no respondio a tiempo."
  tail -n 60 "$DB_LOG_FILE" "$DB_ERR_FILE" 2>/dev/null || true
  exit 1
}

mariadb_is_ready() {
  if command_exists mariadb-admin && mariadb-admin --protocol=tcp --host=127.0.0.1 --port="$DB_PORT" --user=root ping >/dev/null 2>&1; then
    return 0
  fi

  local home
  home="$(mariadb_home || true)"
  if [[ -n "$home" && -x "$home/bin/mariadb-admin" ]] &&
    "$home/bin/mariadb-admin" --protocol=tcp --host=127.0.0.1 --port="$DB_PORT" --user=root ping >/dev/null 2>&1; then
    return 0
  fi

  return 1
}

require_mariadb() {
  if mariadb_is_ready; then
    return 0
  fi

  log "MariaDB no esta levantada en 127.0.0.1:$DB_PORT."
  log "Primero ejecuta: bash levantar_base_linux.sh"
  exit 1
}

build_project() {
  local dotnet_bin="$1"

  log "Restaurando y compilando proyecto..."
  if [[ "$dotnet_bin" == "$DOTNET_ROOT_LOCAL/dotnet" ]]; then
    export DOTNET_ROOT="$DOTNET_ROOT_LOCAL"
  fi

  "$dotnet_bin" restore "$WEB_CSPROJ" >/dev/null
  "$dotnet_bin" build "$WEB_CSPROJ" -c Debug --no-restore >/dev/null
}

wait_for_server() {
  for _ in {1..80}; do
    if curl -fsS "$URL" >/dev/null 2>&1; then
      return 0
    fi
    sleep 0.5
  done

  log "No pude confirmar respuesta en $URL."
  tail -n 60 "$APP_LOG_FILE" "$APP_ERR_FILE" 2>/dev/null || true
  return 1
}

open_browser() {
  [[ "$OPEN_BROWSER" == "1" ]] || return 0
  if command_exists brave-browser; then
    brave-browser "$URL" >/dev/null 2>&1 &
  elif command_exists brave; then
    brave "$URL" >/dev/null 2>&1 &
  elif command_exists xdg-open; then
    xdg-open "$URL" >/dev/null 2>&1 &
  else
    log "Abre esta URL en Brave: $URL"
    return 0
  fi
  log "Navegador abierto en $URL"
}

start_app() {
  mkdir -p "$RUN_DIR"

  if [[ -f "$APP_PID_FILE" ]] && is_running_pid "$(cat "$APP_PID_FILE" 2>/dev/null || true)"; then
    log "La app ya esta corriendo (PID $(cat "$APP_PID_FILE"))."
    open_browser
    return 0
  fi

  if curl -fsS "$URL" >/dev/null 2>&1; then
    log "Ya hay una app respondiendo en $URL."
    open_browser
    return 0
  fi

  local dotnet_bin
  dotnet_bin="$(dotnet_cmd)"
  build_project "$dotnet_bin"

  log "Levantando app en $URL..."
  (
    cd "$WEB_DIR"
    if [[ "$dotnet_bin" == "$DOTNET_ROOT_LOCAL/dotnet" ]]; then
      export DOTNET_ROOT="$DOTNET_ROOT_LOCAL"
    fi
    nohup setsid "$dotnet_bin" bin/Debug/net10.0/SistemaExperto.Web.dll --urls "$URL" </dev/null >"$APP_LOG_FILE" 2>"$APP_ERR_FILE" &
    echo "$!" > "$APP_PID_FILE"
  )

  wait_for_server
  log "App lista (PID $(cat "$APP_PID_FILE"))."
  [[ -n "${MINIMAX_API_KEY:-}" ]] && log "MiniMax activo con modelo ${MINIMAX_MODEL:-MiniMax-M2.7}." || log "MiniMax no configurado."
  [[ -n "${OPENAI_API_KEY:-}" ]] && log "OpenAI activo para recetas y listas de compra con modelo ${OPENAI_MODEL:-gpt-5.4-mini}." || log "OpenAI no configurado para recetas/listas."
  open_browser
}

for arg in "$@"; do
  case "$arg" in
    --db-only)
      DB_ONLY=1
      ;;
    --restart)
      if [[ "$DB_ONLY" == "1" ]]; then
        stop_database
      else
        stop_app
      fi
      ;;
    --stop)
      if [[ "$DB_ONLY" == "1" ]]; then
        stop_database
      else
        stop_app
      fi
      log "Listo."
      exit 0
      ;;
    --no-browser)
      OPEN_BROWSER=0
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      log "Opcion no reconocida: $arg"
      usage
      exit 1
      ;;
  esac
done

load_env
if [[ "$DB_ONLY" == "1" ]]; then
  start_mariadb
  log "OK: base de datos MariaDB lista en 127.0.0.1:$DB_PORT"
else
  require_mariadb
  start_app
fi
