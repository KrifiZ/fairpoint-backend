# The SDK stage runs on the build machine and cross-compiles for the target (arm64 on the Pi), so no emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY dotnet-tools.json global.json ./
RUN dotnet tool restore
COPY src/FairPoint.Api/FairPoint.Api.csproj src/FairPoint.Api/
RUN dotnet restore src/FairPoint.Api/FairPoint.Api.csproj -a $TARGETARCH
COPY src/FairPoint.Api/ src/FairPoint.Api/
RUN dotnet publish src/FairPoint.Api -c Release -a $TARGETARCH --no-restore -o /app
# Migrations run from this bundle in a one-off container before the new API starts.
RUN RID=$([ "$TARGETARCH" = arm64 ] && echo linux-arm64 || echo linux-x64) \
 && dotnet ef migrations bundle -p src/FairPoint.Api -r $RID -o /app/efbundle

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "FairPoint.Api.dll"]
