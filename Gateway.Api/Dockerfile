FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY api/Gateway.Domain/Gateway.Domain.csproj api/Gateway.Domain/
COPY api/Gateway.Application/Gateway.Application.csproj api/Gateway.Application/
COPY api/Gateway.Infrastructure/Gateway.Infrastructure.csproj api/Gateway.Infrastructure/
COPY api/Gateway.Api/Gateway.Api.csproj api/Gateway.Api/
RUN dotnet restore api/Gateway.Api/Gateway.Api.csproj

COPY api/Gateway.Domain api/Gateway.Domain
COPY api/Gateway.Application api/Gateway.Application
COPY api/Gateway.Infrastructure api/Gateway.Infrastructure
COPY api/Gateway.Api api/Gateway.Api
RUN dotnet publish api/Gateway.Api/Gateway.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Gateway.Api.dll"]
