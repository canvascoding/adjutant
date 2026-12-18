# Adjutant HTTP Server - Multi-stage Docker build
# Build: docker build -t adjutant .
# Run:   docker run -p 8080:8080 -v adjutant-data:/app/data adjutant
# Release (the k8s nodes are amd64; works from an arm64 machine too):
#        docker buildx build --platform linux/amd64 -t rockylhotka/adjutant:<version> --push .

# Stage 1: Build. Runs on the build machine's own platform and cross-compiles for the
# target, because the .NET SDK crashes under QEMU emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
ARG TARGETARCH
WORKDIR /src

# Copy project files for layer caching
# Directory.Build.props lives at the repo root and is auto-imported by MSBuild
# from the parent of each .csproj, so we drop it next to the projects in /src.
COPY Directory.Build.props ./
COPY src/Adjutant.Core/Adjutant.Core.csproj Adjutant.Core/
COPY src/Adjutant.Auth/Adjutant.Auth.csproj Adjutant.Auth/
COPY src/Adjutant.HttpServer/Adjutant.HttpServer.csproj Adjutant.HttpServer/

# Restore dependencies
RUN dotnet restore Adjutant.HttpServer/Adjutant.HttpServer.csproj -a $TARGETARCH

# Copy all source files
COPY src/Adjutant.Core/ Adjutant.Core/
COPY src/Adjutant.Auth/ Adjutant.Auth/
COPY src/Adjutant.HttpServer/ Adjutant.HttpServer/

# Build and publish for the target architecture
RUN dotnet publish Adjutant.HttpServer/Adjutant.HttpServer.csproj \
    -c Release \
    -a $TARGETARCH \
    --no-restore \
    -o /app/publish \
    /p:UseAppHost=false

# Stage 2: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime
WORKDIR /app

# The pinned Ubuntu amd64 layer predates the perl-base security update.
RUN if ! dpkg --compare-versions "$(dpkg-query -W -f='${Version}' perl-base)" ge 5.38.2-3.2ubuntu0.9; then \
        apt-get update -o APT::Update::Error-Mode=any && \
        apt-get install -y --no-install-recommends --only-upgrade perl-base && \
        dpkg --compare-versions "$(dpkg-query -W -f='${Version}' perl-base)" ge 5.38.2-3.2ubuntu0.9 && \
        find /var/lib/apt/lists -mindepth 1 -delete; \
    fi

# Create non-root user for security
RUN groupadd -r mcpuser && useradd -r -g mcpuser -d /app -s /sbin/nologin mcpuser

# Create data directories
RUN mkdir -p /app/data/logs /app/data/tokens && \
    chown -R mcpuser:mcpuser /app

# Copy published application
COPY --from=build /app/publish .

# Set environment variables
ENV ASPNETCORE_URLS=http://+:8080
ENV ADJUTANT_CONFIG=/app/data

# Health check
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["bash", "-ec", "exec 3<>/dev/tcp/127.0.0.1/8080; printf 'GET /health HTTP/1.0\\r\\n\\r\\n' >&3; read -r proto status rest <&3; test \"$status\" = 200"]

# Expose MCP and admin ports
EXPOSE 8080

# Switch to non-root user
USER mcpuser

ENTRYPOINT ["dotnet", "Adjutant.HttpServer.dll"]
