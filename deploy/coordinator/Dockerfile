# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY src/NetGuardian.Core/NetGuardian.Core.csproj src/NetGuardian.Core/
COPY src/NetGuardian.Coordinator/NetGuardian.Coordinator.csproj src/NetGuardian.Coordinator/
RUN dotnet restore src/NetGuardian.Coordinator/NetGuardian.Coordinator.csproj

COPY src/NetGuardian.Core/ src/NetGuardian.Core/
COPY src/NetGuardian.Coordinator/ src/NetGuardian.Coordinator/
RUN dotnet publish src/NetGuardian.Coordinator/NetGuardian.Coordinator.csproj \
    -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
RUN groupadd --system --gid 10001 netguardian \
    && useradd --system --uid 10001 --gid netguardian --no-create-home --shell /usr/sbin/nologin netguardian \
    && mkdir -p /var/lib/netguardian-coordinator /etc/netguardian-coordinator \
    && chown -R netguardian:netguardian /var/lib/netguardian-coordinator

WORKDIR /app
COPY --from=build /app/publish ./

ENV DOTNET_EnableDiagnostics=0 \
    NG_COORD_LISTEN=https://0.0.0.0:8443 \
    NG_COORD_DATA_DIR=/var/lib/netguardian-coordinator

USER 10001:10001
EXPOSE 8443

VOLUME ["/var/lib/netguardian-coordinator"]

ENTRYPOINT ["dotnet", "/app/NetGuardian.Coordinator.dll"]
CMD ["serve"]
