# Build from the repository root:
#   docker build -f samples/WorkerExample/Dockerfile -t gearqueue-worker-example .

# WorkerExample is an ASP.NET Core app (it serves /metrics), so it needs the ASP.NET runtime
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS base
USER $APP_UID
WORKDIR /app

# The SDK must support every target framework of the libraries (net8.0;net9.0;net10.0)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["src/Directory.Build.props", "src/"]
COPY ["samples/WorkerExample/WorkerExample.csproj", "samples/WorkerExample/"]
COPY ["samples/SampleUtils/SampleUtils.csproj", "samples/SampleUtils/"]
COPY ["src/GearQueue/GearQueue.csproj", "src/GearQueue/"]
COPY ["src/GearQueue.DependencyInjection/GearQueue.DependencyInjection.csproj", "src/GearQueue.DependencyInjection/"]
COPY ["src/GearQueue.Newtonsoft.Json/GearQueue.Newtonsoft.Json.csproj", "src/GearQueue.Newtonsoft.Json/"]
COPY ["src/GearQueue.PrometheusNet/GearQueue.PrometheusNet.csproj", "src/GearQueue.PrometheusNet/"]
RUN dotnet restore "samples/WorkerExample/WorkerExample.csproj"
COPY . .
WORKDIR "/src/samples/WorkerExample"
RUN dotnet build "./WorkerExample.csproj" -c $BUILD_CONFIGURATION -o /app/build --no-restore

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./WorkerExample.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "WorkerExample.dll"]
