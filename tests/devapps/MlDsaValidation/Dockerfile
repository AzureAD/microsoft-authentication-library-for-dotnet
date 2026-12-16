FROM mcr.microsoft.com/dotnet/sdk:10.0 AS sdk
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS net8
FROM mcr.microsoft.com/devcontainers/base:2.2.7-trixie
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates libicu76 openssl libstdc++6 zlib1g \
    && apt-get clean
COPY --from=sdk /usr/share/dotnet /usr/share/dotnet
COPY --from=net8 /usr/share/dotnet/shared/Microsoft.NETCore.App /usr/share/dotnet/shared/Microsoft.NETCore.App
ENV DOTNET_ROOT=/usr/share/dotnet
ENV PATH="/usr/share/dotnet:${PATH}"
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
WORKDIR /work
