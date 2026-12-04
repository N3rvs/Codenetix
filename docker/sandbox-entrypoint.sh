#!/bin/sh
# Punto de entrada de la imagen del Sandbox (historia 9.3). Prepara en /tmp (tmpfs vacío en cada contenedor) lo que
# no puede ir en la imagen porque depende del proxy de cada instancia, y después ejecuta el comando del contenedor.
#
# Maven 3.9 descarga con su transporte HTTP nativo, que no lee https.proxyHost/https.proxyPort de la JVM (MAVEN_OPTS),
# y su settings.xml no admite variables en <port>: se escribe ~/.m2/settings.xml con el host y el puerto reales del
# proxy CONNECT (CODENETIX_PROXY_HOST/PORT, que fija CodeNetix al crear el contenedor). Lo leen tanto el mvn de la
# imagen como el que descargue un Maven Wrapper. Nunca impide arrancar el contenedor.

write_maven_settings() {
    host="${CODENETIX_PROXY_HOST:-}"
    port="${CODENETIX_PROXY_PORT:-}"

    # Solo un nombre de host y un puerto numérico: nada de lo que llegue aquí se interpreta como XML.
    case "$host" in ''|*[!A-Za-z0-9.-]*) return 0 ;; esac
    case "$port" in ''|*[!0-9]*) return 0 ;; esac
    [ -n "${HOME:-}" ] || return 0
    [ -e "$HOME/.m2/settings.xml" ] && return 0

    mkdir -p "$HOME/.m2" || return 0
    cat > "$HOME/.m2/settings.xml" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!-- Generado por CodeNetix al arrancar el Sandbox: proxy CONNECT de la instancia (solo registros permitidos). -->
<settings xmlns="http://maven.apache.org/SETTINGS/1.2.0">
  <proxies>
    <proxy>
      <id>codenetix-https</id>
      <active>true</active>
      <protocol>https</protocol>
      <host>$host</host>
      <port>$port</port>
      <nonProxyHosts>localhost|127.0.0.1</nonProxyHosts>
    </proxy>
    <proxy>
      <id>codenetix-http</id>
      <active>true</active>
      <protocol>http</protocol>
      <host>$host</host>
      <port>$port</port>
      <nonProxyHosts>localhost|127.0.0.1</nonProxyHosts>
    </proxy>
  </proxies>
</settings>
EOF
}

write_maven_settings 2>/dev/null || true

exec "$@"
