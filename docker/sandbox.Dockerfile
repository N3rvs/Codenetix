# syntax=docker/dockerfile:1
# Imagen del Sandbox (AD-6): un contenedor desechable por Ejecución en el que se ejecuta el código del
# repositorio. Construir desde la raíz del repositorio:
#   docker build -f docker/sandbox.Dockerfile -t codenetix-sandbox .
#
# - SDK de .NET 10 + Node 24 LTS con npm y corepack para pnpm/yarn (sin @anthropic-ai/claude-code: se instala en el volumen codenetix-tools, 2.3).
# - Historia 9.3: Python 3.12 (pip y venv), uv y poetry; JDK 21 (Temurin), Maven 3.9 y Gradle 8. Una sola imagen,
#   con todas las versiones fijadas aquí y comprobadas con --version durante el build. Al arrancar, el punto de entrada
#   (docker/sandbox-entrypoint.sh) escribe ~/.m2/settings.xml con el proxy de la instancia.
# - /tools (volumen codenetix-tools) es del usuario sandbox para que la provisión inicial pueda escribir en él, y
#   /tools/node_modules/.bin:/tools/bin van primero en el PATH.
# - Usuario no root "sandbox" (uid/gid 1000) y WORKDIR /workspace (volumen codenetix-ws-<runId>).
# - CodeNetix lo arranca con el sistema de archivos raíz en solo lectura, /tmp en tmpfs, sin red y sin
#   capacidades; HOME y las cachés (NuGet, pip, uv, poetry, Maven, Gradle) viven en /tmp.

# Imágenes base fijadas por etiqueta y digest (índice multiarquitectura): el build es reproducible y una etiqueta movida
# no cambia lo que entra en la imagen. uv es la imagen oficial de Astral (ghcr.io/astral-sh/uv); Astral publica el mismo
# índice (mismo digest) en Docker Hub como astral/uv, así que donde ghcr.io no sea accesible se puede construir con
#   --build-arg UV_IMAGE=astral/uv:0.10.5@sha256:476133fa2aaddb4cbee003e3dc79a88d327a5dc7cb3179b7f02cabd8fdfbcc6e
# sin cambiar el contenido (el digest es el que manda).
ARG UV_IMAGE=ghcr.io/astral-sh/uv:0.10.5@sha256:476133fa2aaddb4cbee003e3dc79a88d327a5dc7cb3179b7f02cabd8fdfbcc6e

FROM node:24-bookworm-slim@sha256:f3690d9da7fcdea20facb2f14f08cbd0f6e442164d8b4bae44f11e850597b48f AS node
FROM ${UV_IMAGE} AS uv
FROM eclipse-temurin:21.0.12_8-jdk-noble@sha256:4d271cd5e0624598cf563342f47281b09cb364bc13acbbd7251f49f83470018d AS jdk
FROM maven:3.9.15-eclipse-temurin-21@sha256:d6e32a254897415a445654a3c43c30fbc731a4d946cf5c66d1cb9184141c20c1 AS maven
FROM gradle:8.14.6-jdk21@sha256:930141cf2b9d472f3fd024b2e711856bede114ce116e49fcdfb64427b875982d AS gradle

FROM mcr.microsoft.com/dotnet/sdk:10.0

# Node 24 LTS (binario oficial de la imagen node:24) con npm, npx y corepack (pnpm y yarn, historia 9.2).
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -sf ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
 && ln -sf ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && ln -sf ../lib/node_modules/corepack/dist/corepack.js /usr/local/bin/corepack \
 && node --version && npm --version && corepack --version

# Python 3.12 de Ubuntu 24.04 (la base del SDK) con venv y pip. El paquete python3.12 fija la versión menor; los
# parches de seguridad llegan con la base. pip fuera de un venv está bloqueado (PEP 668): el perfil python usa un
# venv en /tmp.
RUN set -eux; \
    apt-get update; \
    apt-get install -y --no-install-recommends python3.12 python3.12-venv python3-pip; \
    rm -rf /var/lib/apt/lists/*; \
    ln -sf python3 /usr/bin/python; \
    python3 -c 'import sys; assert sys.version_info[:2] == (3, 12), sys.version'; \
    python3 --version; python3 -m pip --version; python3 -m venv --help >/dev/null

# uv (binario oficial de su imagen) y poetry instalado aislado con "uv tool" en /opt/uv (nunca en /tmp, que es un
# tmpfs vacío en cada Sandbox).
COPY --from=uv /uv /uvx /usr/local/bin/
RUN set -eux; \
    UV_TOOL_DIR=/opt/uv/tools UV_TOOL_BIN_DIR=/usr/local/bin UV_CACHE_DIR=/tmp/uv-build-cache UV_PYTHON_DOWNLOADS=never \
      uv tool install --python /usr/bin/python3.12 poetry==2.2.1; \
    rm -rf /tmp/uv-build-cache; \
    chmod -R a+rX /opt/uv; \
    uv --version; poetry --version

# JDK 21 LTS (Eclipse Temurin), Maven 3.9 y Gradle 8 (para repos sin wrapper), copiados de sus imágenes oficiales.
ENV JAVA_HOME=/opt/java/openjdk \
    MAVEN_HOME=/usr/share/maven \
    GRADLE_HOME=/opt/gradle
COPY --from=jdk /opt/java/openjdk /opt/java/openjdk
COPY --from=maven /usr/share/maven /usr/share/maven
COPY --from=gradle /opt/gradle /opt/gradle
RUN set -eux; \
    for tool in /opt/java/openjdk/bin/*; do ln -sf "$tool" /usr/local/bin/; done; \
    ln -sf /usr/share/maven/bin/mvn /usr/local/bin/mvn; \
    ln -sf /opt/gradle/bin/gradle /usr/local/bin/gradle; \
    java -version; javac -version; \
    MAVEN_OPTS=-Dmaven.repo.local=/tmp/m2-build mvn --version; \
    GRADLE_USER_HOME=/tmp/gradle-build gradle --version --no-daemon; \
    rm -rf /tmp/m2-build /tmp/gradle-build /root/.m2 /root/.gradle

# Usuario sandbox con uid/gid 1000 (si la base ya trae un usuario o grupo 1000, se elimina).
RUN set -eux; \
    existing_user="$(getent passwd 1000 | cut -d: -f1 || true)"; \
    if [ -n "$existing_user" ]; then userdel -r "$existing_user" 2>/dev/null || userdel "$existing_user"; fi; \
    existing_group="$(getent group 1000 | cut -d: -f1 || true)"; \
    if [ -n "$existing_group" ]; then groupdel "$existing_group"; fi; \
    groupadd --gid 1000 sandbox; \
    useradd --uid 1000 --gid 1000 --no-create-home --home-dir /tmp/home --shell /bin/sh sandbox; \
    mkdir -p /workspace /tools; \
    chown sandbox:sandbox /workspace /tools; \
    chmod 0755 /tools

# Las variables que dependen del proxy (CODENETIX_PROXY_*, MAVEN_OPTS, GRADLE_OPTS) las fija CodeNetix al crear el
# contenedor; las de aquí son los valores por defecto (proxy CONNECT en gateway:8081).
ENV PATH=/tools/node_modules/.bin:/tools/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
    HOME=/tmp/home \
    DOTNET_CLI_HOME=/tmp/home \
    NUGET_PACKAGES=/tmp/nuget \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_GENERATE_ASPNET_CERTIFICATE=false \
    NPM_CONFIG_UPDATE_NOTIFIER=false \
    PIP_CACHE_DIR=/tmp/cache/pip \
    PIP_DISABLE_PIP_VERSION_CHECK=1 \
    UV_CACHE_DIR=/tmp/cache/uv \
    UV_PYTHON_DOWNLOADS=never \
    POETRY_CACHE_DIR=/tmp/cache/poetry \
    PYTHONDONTWRITEBYTECODE=1 \
    GRADLE_USER_HOME=/tmp/gradle \
    CODENETIX_PROXY_HOST=gateway \
    CODENETIX_PROXY_PORT=8081

# Punto de entrada: escribe en /tmp la configuración que depende del proxy (~/.m2/settings.xml, porque Maven 3.9 no
# lee el proxy de la JVM) y ejecuta el comando. Se quitan los CR por si el checkout de Windows los añadió.
COPY docker/sandbox-entrypoint.sh /usr/local/bin/codenetix-sandbox-entrypoint
RUN sed -i 's/\r$//' /usr/local/bin/codenetix-sandbox-entrypoint && chmod 0755 /usr/local/bin/codenetix-sandbox-entrypoint

USER 1000:1000
WORKDIR /workspace

ENTRYPOINT ["/usr/local/bin/codenetix-sandbox-entrypoint"]
CMD ["sleep", "infinity"]
