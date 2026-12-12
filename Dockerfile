# ---- Build stage ----
# The SDK image contains compilers, NuGet, EF tools — everything needed to compile.
# It's ~1GB, which we discard after building.
FROM mcr.microsoft.com/dotnet/sdk:10.0.101 AS build
WORKDIR /src

# Copy the csproj first and restore in its own layer. Docker caches this layer
# by hash — so as long as csproj doesn't change, repeat builds skip `dotnet restore`
# (the slowest step) and go straight to recompiling your changed C# files.
COPY api.csproj ./
RUN dotnet restore api.csproj

# Now copy the rest of the source and publish.
# --no-restore because we already restored above.
COPY . .
# RUN dotnet publish -c Release -o /app/publish --no-restore /p:UseAppHost=false
RUN dotnet publish api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

# ---- Runtime stage ----
# The aspnet image is ~200MB — just the runtime, no SDK. This is what ships.
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# curl is ~2MB extra and lets us HEALTHCHECK against /health without shipping a probe binary.
RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

# Run as non-root. If an attacker ever gets code execution inside the container,
# they're a regular user not root — can't modify the OS image, can't bind privileged ports.
RUN useradd --create-home --shell /bin/bash appuser
USER appuser

COPY --from=build --chown=appuser:appuser /app/publish .

# ASPNETCORE_URLS overrides the default localhost binding so the app listens on all
# interfaces inside the container. Port 8080 chosen because it's an unprivileged port
# (non-root can bind to it); the container runtime (Railway, Render, Docker) maps it to 80/443 externally.
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true

# Container orchestrators use this to decide if the app is alive.
# You'll need to add a /health endpoint — see deployment section below.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --fail http://localhost:8080/health || exit 1

ENTRYPOINT ["dotnet", "api.dll"]