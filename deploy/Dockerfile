# DayManager.Api 多阶段容器构建（Phase 3 · P3-4）
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/DayManager.Core/DayManager.Core.csproj src/DayManager.Core/
COPY src/DayManager.Data/DayManager.Data.csproj src/DayManager.Data/
COPY src/DayManager.Api/DayManager.Api.csproj src/DayManager.Api/
RUN dotnet restore src/DayManager.Api/DayManager.Api.csproj

COPY src/DayManager.Core/ src/DayManager.Core/
COPY src/DayManager.Data/ src/DayManager.Data/
COPY src/DayManager.Api/ src/DayManager.Api/
RUN dotnet publish src/DayManager.Api/DayManager.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends python3 tzdata && rm -rf /var/lib/apt/lists/*

ENV TZ=Asia/Shanghai
ENV ASPNETCORE_URLS=http://+:5080
ENV DAYMANAGER_RUN_MODE=cloud
ENV DAYMANAGER_PUBLIC_MODE=true
ENV Data__DbPath=/data/daymanager.db

VOLUME ["/data", "/app/plugins"]
EXPOSE 5080

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "DayManager.Api.dll"]
