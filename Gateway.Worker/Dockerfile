FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY api/Gateway.Domain/Gateway.Domain.csproj api/Gateway.Domain/
COPY api/Gateway.Application/Gateway.Application.csproj api/Gateway.Application/
COPY api/Gateway.Infrastructure/Gateway.Infrastructure.csproj api/Gateway.Infrastructure/
COPY api/Gateway.Worker/Gateway.Worker.csproj api/Gateway.Worker/
RUN dotnet restore api/Gateway.Worker/Gateway.Worker.csproj

COPY api/Gateway.Domain api/Gateway.Domain
COPY api/Gateway.Application api/Gateway.Application
COPY api/Gateway.Infrastructure api/Gateway.Infrastructure
COPY api/Gateway.Worker api/Gateway.Worker
RUN dotnet publish api/Gateway.Worker/Gateway.Worker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Gateway.Worker.dll"]
