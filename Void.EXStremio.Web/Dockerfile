# multi-arch (x64 + arm64) image for the exstremio addon server.
# build from the repo root:
#   docker build -f Void.EXStremio.Web/Dockerfile -t exstremio Void.EXStremio.Web
#   docker buildx build --platform linux/arm64 -f Void.EXStremio.Web/Dockerfile -t exstremio Void.EXStremio.Web
# run (keys are optional - providers without their env var are skipped at startup):
#   docker run -p 5000:5000 -e ALLOHA_API_KEY=... -e TMDB_API_KEY=... exstremio

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY Void.EXStremio.Web.csproj .
RUN dotnet restore Void.EXStremio.Web.csproj
COPY . .
# TARGETARCH is amd64/arm64 (buildx); plain docker build may leave it empty
RUN ARCH="${TARGETARCH:-amd64}"; [ "$ARCH" = "amd64" ] && ARCH=x64; \
    dotnet publish Void.EXStremio.Web.csproj -c "$BUILD_CONFIGURATION" -r "linux-$ARCH" --self-contained false -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
# chromium powers the alloha CDP fallback (AllohaCdpClient.FindEdge looks for
# /usr/bin/google-chrome-stable); the .deb arch matches dpkg's output.
# curl powers the cdnmovies fetch (its cloudflare waf blocks the .net clienthello)
RUN ARCH=$(dpkg --print-architecture); \
    apt-get update; \
    apt-get install -y --no-install-recommends wget ca-certificates curl; \
    wget -q -O /tmp/chrome.deb "https://dl.google.com/linux/direct/google-chrome-stable_current_${ARCH}.deb"; \
    apt-get install -y --no-install-recommends /tmp/chrome.deb; \
    rm -f /tmp/chrome.deb; \
    rm -rf /var/lib/apt/lists/*
USER app
WORKDIR /app
COPY --from=build /app/publish .
# the server binds 5000 itself (WebServer.ResolvePort / ServerPort config)
EXPOSE 5000
ENTRYPOINT ["dotnet", "Void.EXStremio.Web.dll"]