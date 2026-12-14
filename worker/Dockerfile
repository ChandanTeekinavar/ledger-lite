# syntax=docker/dockerfile:1
# LedgerLite worker (.NET 8). Build context: ./worker
# .NET 8 is kept on purpose: the project targets net8.0 (see global.json and the csproj).

# ---- build: restore and publish the worker only (not the test project) ----
# Compiles on the build machine's own architecture and cross-targets $TARGETARCH (no emulation).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:8.0.428-alpine3.24@sha256:4f4992f8f302150e4adb5e78c324731e968493a30c0638985ba29cb42a858cd6 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/LedgerLite.Worker/LedgerLite.Worker.csproj src/LedgerLite.Worker/
RUN dotnet restore src/LedgerLite.Worker/LedgerLite.Worker.csproj -a $TARGETARCH
COPY src/LedgerLite.Worker src/LedgerLite.Worker
RUN dotnet publish src/LedgerLite.Worker/LedgerLite.Worker.csproj \
    -c Release -a $TARGETARCH -o /out --no-restore --no-self-contained -p:UseAppHost=false -p:DebugType=None -p:DebugSymbols=false

# ---- runtime: ASP.NET Core runtime (the worker serves /healthz and /metrics) + a TTF font ----
FROM mcr.microsoft.com/dotnet/aspnet:8.0.34-alpine3.24@sha256:862a092806bace0c5219879fdbc42da770ac4975a35499ecadc9ede79a21d244
# The app binds its own port (WORKER_PORT), so clear the base image's HTTP_PORTS=8080 default.
ENV ASPNETCORE_HTTP_PORTS= \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0 \
    DOTNET_TieredPGO=0
# PDFsharp needs a TrueType font on Linux; the worker fails at startup without one.
# apk upgrade: security fixes published after the base image was built.
RUN apk upgrade --no-cache \
 && apk add --no-cache font-dejavu=~2.37
WORKDIR /app
COPY --from=build /out .
# The image's built-in non-root user "app" (UID 1654).
USER 1654:1654
EXPOSE 8081
HEALTHCHECK --interval=15s --timeout=3s --start-period=15s --retries=3 \
  CMD wget -q -O /dev/null http://127.0.0.1:8081/healthz || exit 1
ENTRYPOINT ["dotnet", "LedgerLite.Worker.dll"]
