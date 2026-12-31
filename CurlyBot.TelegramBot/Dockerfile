FROM mcr.microsoft.com/dotnet/runtime:10.0 AS base
WORKDIR /app

# ffmpeg и yt-dlp нужны команде /give_me_this для скачивания аудио и видео.
RUN apt-get update && apt-get install -y --no-install-recommends \
    ffmpeg \
    curl \
    ca-certificates \
    unzip \
    && rm -rf /var/lib/apt/lists/*

RUN arch="$(dpkg --print-architecture)" \
    && case "$arch" in \
        amd64) yt_asset=yt-dlp_linux; deno_arch=x86_64 ;; \
        arm64) yt_asset=yt-dlp_linux_aarch64; deno_arch=aarch64 ;; \
        *) echo "Unsupported architecture: $arch" >&2; exit 1 ;; \
    esac \
    && curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/latest/download/${yt_asset}" -o /usr/local/bin/yt-dlp \
    && chmod +x /usr/local/bin/yt-dlp \
    && curl -fsSL "https://github.com/denoland/deno/releases/latest/download/deno-${deno_arch}-unknown-linux-gnu.zip" -o /tmp/deno.zip \
    && unzip -o /tmp/deno.zip -d /usr/local/bin \
    && rm /tmp/deno.zip \
    && chmod +x /usr/local/bin/deno

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["CurlyBot.TelegramBot/CurlyBot.TelegramBot.csproj", "CurlyBot.TelegramBot/"]
COPY ["CurlyBot.Contracts/CurlyBot.Contracts.csproj", "CurlyBot.Contracts/"]
COPY ["CurlyBot.Messaging/CurlyBot.Messaging.csproj", "CurlyBot.Messaging/"]
COPY ["CurlyBot.Clients/CurlyBot.Clients.csproj", "CurlyBot.Clients/"]
RUN dotnet restore "CurlyBot.TelegramBot/CurlyBot.TelegramBot.csproj"

COPY . .
WORKDIR "/src/CurlyBot.TelegramBot"
RUN dotnet build "CurlyBot.TelegramBot.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "CurlyBot.TelegramBot.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .

ENTRYPOINT ["dotnet", "CurlyBot.TelegramBot.dll"]
