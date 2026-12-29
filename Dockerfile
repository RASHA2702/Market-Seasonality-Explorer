# The gateway API as a container image, with the wallet's app for browsers in it. Built with the .NET SDK, then run on
# Microsoft's "chiseled" ASP.NET Core runtime image: no shell, no package manager, a non-root user. The "extra" variant
# adds the time zone database (days and deadlines are in India Standard Time) and culture data. Both versions are pinned;
# raise them (and rebuild) to pick up security fixes, for example monthly.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0.404-noble
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra

FROM ${SDK_IMAGE} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
WORKDIR /source

# Restore first, so the package layer is reused until a project file or package version changes.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/FiatCryptoGateway.Domain/FiatCryptoGateway.Domain.csproj src/FiatCryptoGateway.Domain/
COPY src/FiatCryptoGateway.Application/FiatCryptoGateway.Application.csproj src/FiatCryptoGateway.Application/
COPY src/FiatCryptoGateway.Sandbox/FiatCryptoGateway.Sandbox.csproj src/FiatCryptoGateway.Sandbox/
COPY src/FiatCryptoGateway.Persistence.Postgres/FiatCryptoGateway.Persistence.Postgres.csproj src/FiatCryptoGateway.Persistence.Postgres/
COPY src/FiatCryptoGateway.Api/FiatCryptoGateway.Api.csproj src/FiatCryptoGateway.Api/
RUN dotnet restore src/FiatCryptoGateway.Api/FiatCryptoGateway.Api.csproj

COPY src/ src/
COPY db/migrations/ db/migrations/
RUN dotnet publish src/FiatCryptoGateway.Api/FiatCryptoGateway.Api.csproj \
      --configuration Release --no-restore --output /app -p:UseAppHost=false

# The wallet's app for browsers, which the API gives out at /wallet/. The SDK image serves as a small Linux with git and curl
# here; Flutter itself comes from its own repository, in the version the app is made with.
FROM ${SDK_IMAGE} AS wallet-app
RUN apt-get update && apt-get install --yes --no-install-recommends unzip && rm -rf /var/lib/apt/lists/*
WORKDIR /source
COPY app/get-flutter.sh ./
RUN ./get-flutter.sh /opt/flutter && /opt/flutter/bin/flutter precache --web
COPY app/pubspec.yaml app/pubspec.lock ./
RUN /opt/flutter/bin/flutter pub get --enforce-lockfile
COPY app/fonts/ fonts/
COPY app/web/ web/
COPY app/lib/ lib/
RUN /opt/flutter/bin/flutter build web --release --wasm --no-web-resources-cdn --base-href /wallet/ --no-pub

FROM ${RUNTIME_IMAGE}
WORKDIR /app
COPY --from=build /app .
COPY --from=wallet-app /source/build/web wallet-app

# The image's non-root user (UID 1654). The API listens on 8080 over plain HTTP inside the container network; the
# HTTPS proxy in front of it terminates TLS. There is no curl or shell, so the health check asks the API itself.
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=5s --start-period=30s --retries=3 \
  CMD ["dotnet", "FiatCryptoGateway.Api.dll", "--health-check"]
ENTRYPOINT ["dotnet", "FiatCryptoGateway.Api.dll"]
