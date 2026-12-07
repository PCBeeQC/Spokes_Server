# Specify explicit versions for external dependencies so they can be tested and updated manually
ARG LIVEKIT_VERSION=v1.13.11
ARG CASDOOR_VERSION=4.15.0
ARG APP_VERSION=dev
ARG SPOKES_RELAY_KEY=

FROM livekit/livekit-server:${LIVEKIT_VERSION} AS livekit
FROM casbin/casdoor:${CASDOOR_VERSION} AS casdoor

# Use the official .NET SDK image to build the app
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

# Copy the project file and restore dependencies
COPY ["Directory.Build.props", "./"]
COPY ["Spokes_Server/Spokes_Server.csproj", "Spokes_Server/"]
RUN dotnet restore "Spokes_Server/Spokes_Server.csproj" -r linux-x64

# Copy the rest of the source code
COPY . .
WORKDIR "/src/Spokes_Server"



# Publish the application
FROM build AS publish
ARG APP_VERSION
RUN dotnet publish "Spokes_Server.csproj" -c Release -r linux-x64 --no-self-contained -o /app/publish /p:UseAppHost=false /p:InformationalVersion=${APP_VERSION}

# Use the official .NET ASP.NET runtime image for the final image
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS final

# Install runtime utilities (Family Edition does not require Chromium/PuppeteerSharp)
RUN apt-get update && apt-get install -y --no-install-recommends \
    supervisor \
    curl \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENV DataPath="/data"
ENV SPOKES_ENTRY_DLL="Spokes_Server.dll"
ARG SPOKES_RELAY_KEY
ENV SPOKES_RELAY_KEY=${SPOKES_RELAY_KEY}
COPY --from=publish /app/publish .

# Copy LiveKit Server binary from the specific version image
COPY --from=livekit /livekit-server .

# Copy Casdoor binary from the specific version image
COPY --from=casdoor / /app/casdoor

# Copy Supervisor configuration and entrypoint script
COPY supervisord.conf .
COPY entrypoint.sh .
COPY wan_ip_monitor.sh .
RUN chmod +x entrypoint.sh wan_ip_monitor.sh

ENTRYPOINT ["/bin/bash", "/app/entrypoint.sh"]
