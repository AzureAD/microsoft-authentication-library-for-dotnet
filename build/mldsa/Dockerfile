FROM mcr.microsoft.com/dotnet/sdk:10.0 AS sdk
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime8
FROM mcr.microsoft.com/powershell:7.5-debian-12 AS shell
FROM mcr.microsoft.com/devcontainers/base:trixie
COPY --from=sdk /usr/share/dotnet /usr/share/dotnet
COPY --from=runtime8 /usr/share/dotnet/shared/Microsoft.NETCore.App /usr/share/dotnet/shared/Microsoft.NETCore.App
COPY --from=shell /opt/microsoft/powershell/7 /opt/microsoft/powershell/7
ENV DOTNET_ROOT=/usr/share/dotnet
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
ENV PATH=/usr/share/dotnet:/opt/microsoft/powershell/7:${PATH}
WORKDIR /repo
RUN openssl list -key-managers | grep ML-DSA-87 && pwsh -NoProfile -Command '$PSVersionTable.PSVersion'
