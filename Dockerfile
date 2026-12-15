# syntax=docker/dockerfile:1
# Two images from one file: `--target web` (API and the React app) and `--target worker`.
# Base images are pinned by digest, so a re-pushed tag can't change what gets built.

FROM node:22.23.5-bookworm-slim@sha256:be979e5523c76fa4d5ca4ebd3099078f220aa47ec39c48ad5b5df9314debd6eb AS spa
WORKDIR /repo/web
COPY web/package.json web/package-lock.json web/.npmrc ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# Vite writes to ../src/AccessReview.Web/wwwroot, as it does in a checkout.
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /repo
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/AccessReview.Core/AccessReview.Core.csproj src/AccessReview.Core/
COPY src/AccessReview.Web/AccessReview.Web.csproj src/AccessReview.Web/
COPY src/AccessReview.Worker/AccessReview.Worker.csproj src/AccessReview.Worker/
# Restore before copying the code, so a code change doesn't download every package again.
RUN dotnet restore src/AccessReview.Web/AccessReview.Web.csproj \
 && dotnet restore src/AccessReview.Worker/AccessReview.Worker.csproj
COPY src/ src/
RUN dotnet publish src/AccessReview.Web/AccessReview.Web.csproj -c Release --no-restore -o /out/web \
 && dotnet publish src/AccessReview.Worker/AccessReview.Worker.csproj -c Release --no-restore -o /out/worker

# Chiseled: no shell, no package manager, runs as the non-root "app" user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb AS web
WORKDIR /app
# Chiseled images have no time zone database, and App:TimeZone needs one (#63). The SDK image's
# copy is the same Ubuntu tzdata package, and it updates whenever the SDK image is bumped.
COPY --from=build /usr/share/zoneinfo /usr/share/zoneinfo
COPY --from=build /out/web ./
COPY --from=spa /repo/src/AccessReview.Web/wwwroot ./wwwroot
ENV ASPNETCORE_URLS=https://+:8443
EXPOSE 8443
# The chiseled images already default to this user; saying so keeps it true if the base changes.
USER app
ENTRYPOINT ["dotnet", "AccessReview.Web.dll"]

FROM mcr.microsoft.com/dotnet/runtime:10.0.16-noble-chiseled@sha256:d48976a2bf145ee021de64e30f7db1a5d5a066f696382b0d35bf79f57e3b8485 AS worker
WORKDIR /app
COPY --from=build /usr/share/zoneinfo /usr/share/zoneinfo
COPY --from=build /out/worker ./
USER app
ENTRYPOINT ["dotnet", "AccessReview.Worker.dll"]
