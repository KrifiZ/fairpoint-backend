FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/FairPoint.Api/FairPoint.Api.csproj src/FairPoint.Api/
RUN dotnet restore src/FairPoint.Api/FairPoint.Api.csproj
COPY src/FairPoint.Api/ src/FairPoint.Api/
RUN dotnet publish src/FairPoint.Api -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "FairPoint.Api.dll"]
