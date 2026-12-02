# Visit https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

# pg_dump/pg_restore of PostgreSQL 17 from the PGDG apt repository, so the client
# matches the PostgreSQL 17 server (pg_dump must be >= the server version).
# Installing the postgresql-client-17 package would also pull in
# postgresql-client-common, whose Perl version wrapper (pg_wrapper) adds ~55 MB
# of Perl. This stage therefore only downloads the packages: the runtime image
# installs libpq5 from its .deb and takes the two unmodified binaries out of
# postgresql-client-17 (see NOTICE, "Operating system packages").
# Keep this stage identical in the Web Dockerfile.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0.13 AS pgclient
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl gnupg \
    && install -d /usr/share/postgresql-common/pgdg \
    && curl -fsSL https://www.postgresql.org/media/keys/ACCC4CF8.asc \
        -o /usr/share/postgresql-common/pgdg/apt.postgresql.org.asc \
    && echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt $(. /etc/os-release && echo $VERSION_CODENAME)-pgdg main" \
        > /etc/apt/sources.list.d/pgdg.list \
    && apt-get update \
    && mkdir -p /pgclient/debs /pgclient/root \
    && cd /pgclient/debs \
    && apt-get download libpq5 postgresql-client-17 \
    && dpkg-deb -x postgresql-client-17_*.deb /pgclient/root \
    && dpkg-deb -W --showformat='${binary:Package}\t${Version}\t${source:Package}\t${source:Version}\n' \
        postgresql-client-17_*.deb > /pgclient/os-package.txt \
    && test -x /pgclient/root/usr/lib/postgresql/17/bin/pg_dump \
    && test -x /pgclient/root/usr/lib/postgresql/17/bin/pg_restore

# This stage is used when run by VS in quick mode (default for debug configuration).
FROM mcr.microsoft.com/dotnet/runtime:10.0.13 AS base
USER root
# Npgsql probes GSSAPI during startup — keep libgssapi-krb5-2 so password-
# authenticated deployments do not emit a native-library load error.
# pg_dump/pg_restore are required because the Host owns the database: it takes
# the scheduled and pre-migration backups and runs the one-shot startup restore
# (see the pgclient stage above). They keep their Debian paths and are on PATH
# as /usr/bin/pg_dump and /usr/bin/pg_restore, as with the full package.
# openssl is used by the SMB control-plane PKI generator (see below).
# netbase (/etc/services, /etc/protocols) came in with the full client package
# before; kept so name-based service lookups behave as they did.
RUN --mount=type=bind,from=pgclient,source=/pgclient/debs,target=/tmp/pgclient \
    apt-get update && apt-get install -y --no-install-recommends \
        libgssapi-krb5-2 ca-certificates openssl netbase /tmp/pgclient/libpq5_*.deb \
    && rm -rf /var/lib/apt/lists/*
COPY --from=pgclient /pgclient/root/usr/lib/postgresql/17/bin/pg_dump /pgclient/root/usr/lib/postgresql/17/bin/pg_restore /usr/lib/postgresql/17/bin/
COPY --from=pgclient /pgclient/root/usr/share/doc/postgresql-client-17/copyright /usr/share/doc/postgresql-client-17/copyright
RUN ln -s ../lib/postgresql/17/bin/pg_dump /usr/bin/pg_dump \
    && ln -s ../lib/postgresql/17/bin/pg_restore /usr/bin/pg_restore \
    && ! ldd /usr/lib/postgresql/17/bin/pg_dump /usr/lib/postgresql/17/bin/pg_restore | grep -F 'not found' \
    && pg_dump --version && pg_restore --version
# Project license and notices, and the exact list of OS packages in this image
# with their source packages (see NOTICE, "Operating system packages"). Keep
# this after the last apt-get install so the list is complete. The list also
# names postgresql-client-17, the package pg_dump/pg_restore were taken from.
COPY --chmod=0644 LICENSE NOTICE /usr/share/doc/kaimo/
RUN --mount=type=bind,from=pgclient,source=/pgclient/os-package.txt,target=/tmp/pgclient-os-package.txt \
    chmod 0755 /usr/share/doc/kaimo \
    && { dpkg-query -W -f='${binary:Package}\t${Version}\t${source:Package}\t${source:Version}\n'; \
         cat /tmp/pgclient-os-package.txt; } \
        | sort > /usr/share/doc/kaimo/os-packages.txt
# SMB control-plane PKI generator, run idempotently on every Host start by
# ControlPlanePkiBootstrap (formerly the separate pki-init image). It lives in
# src/samba-vfs/ and is GPL-3.0-or-later: a separate program the Host only
# executes, shipped with its license text. Kept in the base stage so Visual
# Studio's fast-mode debugging (which runs the base stage) has it too.
COPY --chmod=0755 src/samba-vfs/generate-control-plane-certs.sh /usr/local/bin/generate-control-plane-certs
COPY --chmod=0644 src/samba-vfs/LICENSE /usr/share/doc/kaimo/generate-control-plane-certs.LICENSE
USER $APP_UID
WORKDIR /app


# Build on the native build platform, but publish only the runtime assets for
# the target architecture. Without -a, packages such as SkiaSharp copy native
# binaries for every supported OS/architecture into the image.
# SDK pinned to a patch version: newer SDKs prune packages that the framework
# already contains from deps.json, which changes the NuGet license hash below.
# Bump SDK and runtime together, then run third-party/nuget/update-licenses.py.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.402 AS build
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH
WORKDIR /src
# nuget.config first → deterministic restore (nuget.org as sole source).
COPY ["nuget.config", "."]
# Central Package Management: restore reads all package versions from here.
COPY ["Directory.Packages.props", "."]
COPY ["src/Kaimo_File_Server.Host/Kaimo_File_Server.Host.csproj", "src/Kaimo_File_Server.Host/"]
COPY ["src/Kaimo_File_Server.Core/Kaimo_File_Server.Core.csproj", "src/Kaimo_File_Server.Core/"]
COPY ["src/Kaimo_File_Server.Infrastructure/Kaimo_File_Server.Infrastructure.csproj", "src/Kaimo_File_Server.Infrastructure/"]
COPY ["src/Kaimo_File_Server.Search/Kaimo_File_Server.Search.csproj", "src/Kaimo_File_Server.Search/"]
RUN dotnet restore "./src/Kaimo_File_Server.Host/Kaimo_File_Server.Host.csproj" -a $TARGETARCH
# Copy only source code into build image — no tests/, docs/, tools/ and no
# IDE/build artifacts (additionally kept out by .dockerignore from context).
COPY src/ src/
WORKDIR "/src/src/Kaimo_File_Server.Host"
RUN dotnet publish "./Kaimo_File_Server.Host.csproj" \
    -c $BUILD_CONFIGURATION \
    -a $TARGETARCH \
    --no-restore \
    --no-self-contained \
    -o /app/publish \
    /p:UseAppHost=false

# This stage is used in production or when run by VS in regular mode (default if debug configuration is not used).
FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
# License texts and notices of the NuGet packages published into /app (see
# NOTICE, "Third-party components"). After a package change, regenerate them with
# third-party/nuget/update-licenses.py — the build fails while the file belongs
# to a different package list than this application's deps.json.
COPY --chmod=0644 third-party/nuget/Kaimo_File_Server.Host.THIRD_PARTY_LICENSES.txt /usr/share/doc/kaimo/NUGET_THIRD_PARTY_LICENSES.txt
RUN sum=$(grep -o '"path": "[^"]*"' Kaimo_File_Server.Host.deps.json | cut -d'"' -f4 | LC_ALL=C sort -u | sha256sum | cut -d' ' -f1) \
    && grep -qx "Package list SHA-256: $sum" /usr/share/doc/kaimo/NUGET_THIRD_PARTY_LICENSES.txt \
    || { echo "third-party/nuget/Kaimo_File_Server.Host.THIRD_PARTY_LICENSES.txt does not match the published packages: run third-party/nuget/update-licenses.py" >&2; exit 1; }
ENTRYPOINT ["dotnet", "Kaimo_File_Server.Host.dll"]
