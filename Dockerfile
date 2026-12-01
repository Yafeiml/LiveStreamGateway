# ==========================================================
# LiveStreamGateway Multi-Stage Dockerfile (.NET 10 + FFmpeg)
# Supports: linux/amd64, linux/arm64
# ==========================================================

# 1. Build Stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project file and restore dependencies
COPY ["LiveStreamGateway.csproj", "global.json", "./"]
RUN dotnet restore "LiveStreamGateway.csproj"

# Copy source code and wwwroot
COPY . .
RUN dotnet publish "LiveStreamGateway.csproj" -c Release -o /app/publish /p:UseAppHost=false

# 2. Runtime Stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
ARG TARGETARCH

# The official yt-dlp standalone binaries include the matching EJS scripts.
RUN apt-get update && \
    apt-get install -y --no-install-recommends \
        ffmpeg \
        ca-certificates \
        tzdata \
        curl unzip && \
    case "$TARGETARCH" in \
      amd64) yasset=yt-dlp_linux; ysha=249ddb058234276bc449b9cd9492aad9f133bda5923c61a9e39983ae114ef17d; \
             darch=x86_64; dsha=e890975bc2549807bbcc0b584ffafda72cc7c93349dd99c80483dd784f6c4609 ;; \
      arm64) yasset=yt-dlp_linux_aarch64; ysha=fb847a2e4a9ddc8cf5fcfb4bb7f42ba8969ecf72068def0278074f9d300bd13c; \
             darch=aarch64; dsha=d49596c20b9788cf8f5d8ddf644103d4bde56ed239753f0bdb92ba9361d51905 ;; \
      *) exit 1 ;; \
    esac && \
    curl -fsSL --retry 3 "https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/$yasset" -o /usr/local/bin/yt-dlp && \
    echo "$ysha  /usr/local/bin/yt-dlp" | sha256sum -c - && chmod 755 /usr/local/bin/yt-dlp && \
    curl -fsSL --retry 3 "https://github.com/denoland/deno/releases/download/v2.9.8/deno-${darch}-unknown-linux-gnu.zip" -o /tmp/deno.zip && \
    echo "$dsha  /tmp/deno.zip" | sha256sum -c - && unzip -p /tmp/deno.zip deno > /usr/local/bin/deno && \
    chmod 755 /usr/local/bin/deno && rm /tmp/deno.zip && rm -rf /var/lib/apt/lists/*

# Set default timezone to Asia/Shanghai
ENV TZ=Asia/Shanghai
RUN ln -snf /usr/share/zoneinfo/$TZ /etc/localtime && echo $TZ > /etc/timezone

# Copy published application
COPY --from=build /app/publish .

# Create directory for HLS stream segments
RUN mkdir -p /app/hls_stream

# Expose HTTP service port
EXPOSE 9898

# Start the gateway
ENTRYPOINT ["dotnet", "LiveStreamGateway.dll"]
