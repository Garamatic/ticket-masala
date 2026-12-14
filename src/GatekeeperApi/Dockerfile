# Build Stage
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src

# Copy csproj and restore as distinct layers (Caching Strategy)
COPY ["src/GatekeeperApi/GatekeeperApi.csproj", "GatekeeperApi/"]
COPY ["src/TicketMasala.Domain/TicketMasala.Domain.csproj", "TicketMasala.Domain/"]
COPY ["src/RabbitMqConnector/RabbitMqConnector/RabbitMqConnector.csproj", "RabbitMqConnector/RabbitMqConnector/"]
# Portable publish: a hardcoded -r linux-x64 breaks arm64 hosts at startup
RUN dotnet restore "GatekeeperApi/GatekeeperApi.csproj"

# Copy everything and publish
COPY src/ .
WORKDIR "/src/GatekeeperApi"
RUN dotnet publish "GatekeeperApi.csproj" -c Release -o /app/publish /p:UseAppHost=false /p:DebugSymbols=false /p:DebugType=none --no-restore

# Build a minimal healthcheck probe (no shell/curl in chiseled images)
WORKDIR /tmp/healthcheck
RUN dotnet new console --force && \
    cat <<'EOF' > Program.cs
using System.Net.Http;
class Program {
    static int Main() {
        try {
            var client = new HttpClient { Timeout = System.TimeSpan.FromSeconds(5) };
            var resp = client.GetAsync("http://localhost:8080/health").Result;
            return resp.IsSuccessStatusCode ? 0 : 1;
        } catch { return 1; }
    }
}
EOF
RUN dotnet publish -c Release -o /app/healthcheck --no-restore

# Runtime Stage (Chiseled — minimal attack surface)
FROM mcr.microsoft.com/dotnet/nightly/aspnet:10.0-noble-chiseled-extra@sha256:4e97a790ca94f05558ade635020e0f8cf8a71802b3f3bca86d3d18160bc07410 AS final
WORKDIR /app

COPY --from=build /app/publish .
COPY --from=build /app/healthcheck /app/healthcheck

# Use the built-in non-root app user (UID 1654)
USER 1654

ENTRYPOINT ["dotnet", "GatekeeperApi.dll"]
