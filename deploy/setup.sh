#!/usr/bin/env bash
# Sets up Nabu after "git clone": asks for the few settings it needs (your address, your SQL Server's connection string,
# the Cloudflare Tunnel's token and your mail server), writes deploy/.env, then builds and starts Nabu with Docker
# Compose and shows the setup code for the first account.
#
#   deploy/setup.sh              # ask, write .env, start Nabu
#   deploy/setup.sh --no-start   # ask and write .env only
#
# It never changes an existing .env: edit that file instead, then run "docker compose up -d --build" in deploy/.
set -euo pipefail

start=true
case "${1:-}" in
    "") ;;
    --no-start) start=false ;;
    -h|--help) sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unknown option: $1 (see --help)" >&2; exit 2 ;;
esac
cd "$(dirname "$0")"

if [ -e .env ]; then
    echo "deploy/.env already exists, so nothing was changed. Edit it, then start Nabu from the deploy folder with:" >&2
    echo "  docker compose up -d --build" >&2
    echo "To start again from the beginning, move .env away first (it holds Nabu's database password and any encryption key)." >&2
    exit 1
fi

if [ "$start" = true ] && ! docker compose version >/dev/null 2>&1; then
    echo "Docker with the Compose plugin is needed (docker compose version). Install it first: docs/install.md." >&2
    exit 1
fi

# ask NAME "Question" [default] [secret]: reads an answer into NAME. Single quotes are refused: .env quotes each value
# with them so that "$", "#" and spaces are kept as they are.
ask() {
    local name="$1" question="$2" default="${3:-}" secret="${4:-}" answer question_text
    while true; do
        if [ -n "$default" ]; then question_text="$question [$default]: "; else question_text="$question: "; fi
        if [ -n "$secret" ]; then
            read -r -s -p "$question_text" answer; echo
        else
            read -r -p "$question_text" answer
        fi
        answer="${answer:-$default}"
        if [[ "$answer" == *"'"* ]]; then
            echo "  A value cannot contain a single quote ('). Change it, or write .env by hand (see .env.example)."
            continue
        fi
        printf -v "$name" '%s' "$answer"
        return 0
    done
}

required() { [ -n "$2" ] || { echo "  $1 is required."; return 1; }; }

# split_connection STRING: splits a SQL Server connection string into sql_server (where the server is, and how to
# connect: everything but the login) and sql_admin_credentials (User Id, Password, Authentication, Integrated Security
# and their other names). Pairs are split at ";" as SqlClient does: a value that starts with a double quote runs to its
# closing quote ("" inside is a quote), so a ";" in a quoted password stays in the password.
split_connection() {
    local text="$1" state=key segment="" c i key part
    local -a segments=()
    for (( i = 0; i < ${#text}; i++ )); do
        c="${text:i:1}"
        case "$state" in
            key) [ "$c" = "=" ] && state=start ;;
            start) if [ "$c" = '"' ]; then state=quoted; elif [[ "$c" != [[:space:]] && "$c" != ";" ]]; then state=plain; fi ;;
            quoted) [ "$c" = '"' ] && state=closed ;;
            closed) [ "$c" = '"' ] && state=quoted ;;
        esac
        if [ "$c" = ";" ] && [ "$state" != quoted ]; then
            segments+=("$segment"); segment=""; state=key
        else
            segment+="$c"
        fi
    done
    segments+=("$segment")
    sql_server=""; sql_admin_credentials=""
    for part in "${segments[@]}"; do
        [[ "$part" =~ ^[[:space:]]*$ ]] && continue
        key="${part%%=*}"; key="${key,,}"
        key="$(printf '%s' "$key" | tr -s '[:space:]' ' ')"; key="${key# }"; key="${key% }"
        case "$key" in
            "user id"|uid|user|password|pwd|authentication|"integrated security"|trusted_connection)
                sql_admin_credentials+="${sql_admin_credentials:+;}$part" ;;
            *) sql_server+="${sql_server:+;}$part" ;;
        esac
    done
}

# A password for Nabu's own SQL login that meets SQL Server's password policy, with nothing a connection string or
# .env would need to escape.
random_password() { printf '%s-Aa1' "$(LC_ALL=C tr -dc 'A-Za-z0-9' </dev/urandom 2>/dev/null | head -c 32)"; }

echo "Nabu setup. Your answers are written to deploy/.env, readable by you only. Press Enter to take a [default]."
echo

while true; do
    ask public_url "Public address of Nabu, as in the tunnel's public hostname (https://...)"
    public_url="${public_url%/}"
    [[ "$public_url" =~ ^https://[^/[:space:]]+$ ]] && break
    echo "  Give the address only, starting with https://, for example https://nabu.example.com"
done
host="${public_url#https://}"
domain="$host"
if [[ "$host" == *.*.* ]]; then domain="${host#*.}"; fi

echo
echo "Your SQL Server, as an administrator's connection string with a SQL login, for example:"
echo "  Server=tcp:sql.example.com,1433;User Id=sa;Password=...;Encrypt=True;TrustServerCertificate=True"
echo "It is used only to create Nabu's databases and Nabu's own login; the running server never sees it."
while true; do
    ask sql_connection "SQL Server connection string (hidden)" "" secret
    required "The connection string" "$sql_connection" || continue
    split_connection "$sql_connection"
    if [[ ! "${sql_server,,}" =~ (^|;)[[:space:]]*(server|data[[:space:]]+source|address|addr|network[[:space:]]+address)[[:space:]]*= ]]; then
        echo "  It needs Server=<your SQL Server>."; continue
    fi
    if [[ ! "${sql_admin_credentials,,}" =~ (^|;)[[:space:]]*(password|pwd|authentication)[[:space:]]*= ]]; then
        echo "  It needs the administrator's login: User Id=... and Password=..."; continue
    fi
    break
done

echo
echo "The Cloudflare Tunnel: in Cloudflare Zero Trust > Networks > Tunnels, create a tunnel (Cloudflared) and give it the"
echo "public hostname $host with service type HTTP and URL web:8080. Paste its token (or the whole install command)."
while true; do
    ask tunnel_token "Tunnel token (hidden)" "" secret
    tunnel_token="${tunnel_token##* }"   # the install command ends with the token
    required "The tunnel token" "$tunnel_token" && break
done

echo
echo "Email, for invitations and password resets, through your SMTP server."
while true; do ask smtp_host "SMTP server"; required "The SMTP server" "$smtp_host" && break; done
while true; do
    ask smtp_port "SMTP port" "587"
    [[ "$smtp_port" =~ ^[0-9]+$ ]] && [ "$smtp_port" -ge 1 ] && [ "$smtp_port" -le 65535 ] && break
    echo "  The port is a number from 1 to 65535."
done
while true; do
    ask smtp_security "Security (None, StartTls or SslOnConnect)" "StartTls"
    case "${smtp_security,,}" in
        none) smtp_security=None; break ;;
        starttls) smtp_security=StartTls; break ;;
        sslonconnect) smtp_security=SslOnConnect; break ;;
        *) echo "  Choose None, StartTls or SslOnConnect." ;;
    esac
done
ask smtp_user "SMTP user name (empty if none)"
smtp_password=""
if [ -n "$smtp_user" ]; then ask smtp_password "SMTP password (hidden)" "" secret; fi
while true; do
    ask from_address "Send email as" "nabu@$domain"
    [[ "$from_address" =~ ^[^@[:space:]]+@[^@[:space:]]+$ ]] && break
    echo "  Give an email address, for example nabu@$domain"
done

echo
echo "Nabu can encrypt stored screenshots, exports and its sign-in keys at rest, with a key kept in .env. If this SQL"
echo "Server already holds Nabu's databases from an earlier install, answer n and copy the Storage__Encryption__ lines"
echo "from that install's .env: Nabu cannot start with a different key."
encryption_key=""
ask encrypt "Encrypt stored files at rest? (y/n)" "y"
if [[ "${encrypt,,}" == y* ]]; then
    encryption_key="$(head -c 32 /dev/urandom | base64 | tr -d '\n')"
fi

umask 077
{
    echo "# Written by setup.sh on $(date -u +%Y-%m-%d). Settings and their meaning: .env.example and docs/install.md."
    echo "# Keep a copy of this file somewhere safe: it holds Nabu's database password and its encryption key."
    echo "PublicBaseUrl='$public_url'"
    echo "SQL_SERVER='$sql_server'"
    echo "SQL_ADMIN_CREDENTIALS='$sql_admin_credentials'"
    echo "NABU_DB_PASSWORD='$(random_password)'"
    echo "TUNNEL_TOKEN='$tunnel_token'"
    echo "Email__Provider=Smtp"
    echo "Email__FromAddress='$from_address'"
    echo "Email__Smtp__Host='$smtp_host'"
    echo "Email__Smtp__Port='$smtp_port'"
    echo "Email__Smtp__Security='$smtp_security'"
    echo "Email__Smtp__Username='$smtp_user'"
    echo "Email__Smtp__Password='$smtp_password'"
    echo "Authentication__Microsoft__Enabled=false"
    if [ -n "$encryption_key" ]; then
        echo "Storage__Encryption__Enabled=true"
        echo "Storage__Encryption__Key='$encryption_key'"
    else
        echo "Storage__Encryption__Enabled=false"
    fi
} > .env
echo
echo "Wrote deploy/.env."
if [ -n "$encryption_key" ]; then
    echo "Back it up somewhere other than this server: without Storage__Encryption__Key, encrypted files cannot be read."
fi

if [ "$start" = false ]; then
    echo "Start Nabu from the deploy folder with: docker compose up -d --build"
    exit 0
fi

echo
echo "Building and starting Nabu. The first build takes a few minutes."
if ! docker compose up -d --build; then
    echo >&2
    echo "Nabu did not start: see the messages above." >&2
    if [ -n "$(docker compose ps -a -q provision 2>/dev/null)" ]; then
        echo "The database step (provision) said:" >&2
        docker compose logs --no-log-prefix provision 2>/dev/null | tail -n 20 >&2 || true
    fi
    echo "Fix the problem (the settings are in deploy/.env), then run in the deploy folder: docker compose up -d --build" >&2
    exit 1
fi

echo "Waiting for the setup code (up to 3 minutes)..."
for _ in $(seq 1 36); do
    line="$(docker compose logs --no-log-prefix web 2>/dev/null | grep -i 'setup code' | tail -n 1 | sed 's/^[[:space:]]*//' || true)"
    if [ -z "$line" ] && [ "$(docker compose ps -a --format '{{.State}}' web 2>/dev/null)" = restarting ]; then
        echo >&2
        echo "The web server stopped while starting. Its log says why:" >&2
        docker compose logs --no-log-prefix --tail 30 web >&2 || true
        echo "Fix the setting in deploy/.env, then run in the deploy folder: docker compose up -d" >&2
        exit 1
    fi
    if [ -n "$line" ]; then
        echo
        echo "$line"
        echo
        echo "Open that address and enter the code to create the first account. Next steps: docs/install.md."
        exit 0
    fi
    sleep 5
done
echo "No setup code yet. See what the web server says with: docker compose logs web" >&2
exit 1
