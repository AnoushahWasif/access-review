# syntax=docker/dockerfile:1
# Two images from one file: `--target web` (API and the React app) and `--target worker`.
# Base images are pinned by digest, so a re-pushed tag can't change what gets built.

FROM node:22.24.0-bookworm-slim@sha256:c88745c2d38bc82ba20d2bdfdb18423b1d2b8968dbcfc6dbae140044ed14b31e AS spa
WORKDIR /repo/web
COPY web/package.json web/package-lock.json web/.npmrc ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# Vite writes to ../src/AccessReview.Web/wwwroot, as it does in a checkout.
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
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
 && dotnet publish src/AccessReview.Worker/AccessReview.Worker.csproj -c Release --no-restore -o /out/worker \
 && mkdir /out/anchors

# Chiseled: no shell, no package manager, runs as the non-root "app" user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb AS web
WORKDIR /app
# Chiseled images have no time zone database, and App:TimeZone needs one (#63). The SDK image's
# copy is the same Ubuntu tzdata package, and it updates whenever the SDK image is bumped.
COPY --from=build /usr/share/zoneinfo /usr/share/zoneinfo
COPY --from=build /out/web ./
COPY --from=spa /repo/src/AccessReview.Web/wwwroot ./wwwroot
# Empty, and owned by app: a new volume mounted here takes this owner, or the worker couldn't write to it.
COPY --from=build --chown=app:app /out/anchors /anchors
ENV ASPNETCORE_URLS=https://+:8443
EXPOSE 8443
# The chiseled images already default to this user; saying so keeps it true if the base changes.
USER app
ENTRYPOINT ["dotnet", "AccessReview.Web.dll"]

FROM mcr.microsoft.com/dotnet/runtime:10.0.16-noble-chiseled@sha256:4b36d20ce5c8478d4510d9c122decdbc449b9265784cf0c5d2f7955aefead3d0 AS worker
WORKDIR /app
COPY --from=build /usr/share/zoneinfo /usr/share/zoneinfo
COPY --from=build /out/worker ./
COPY --from=build --chown=app:app /out/anchors /anchors
USER app
ENTRYPOINT ["dotnet", "AccessReview.Worker.dll"]
