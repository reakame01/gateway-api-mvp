FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY api/MockBank.Domain/MockBank.Domain.csproj api/MockBank.Domain/
COPY api/MockBank.Application/MockBank.Application.csproj api/MockBank.Application/
COPY api/MockBank.Infrastructure/MockBank.Infrastructure.csproj api/MockBank.Infrastructure/
COPY api/MockBank.Api/MockBank.Api.csproj api/MockBank.Api/
RUN dotnet restore api/MockBank.Api/MockBank.Api.csproj

COPY api/MockBank.Domain api/MockBank.Domain
COPY api/MockBank.Application api/MockBank.Application
COPY api/MockBank.Infrastructure api/MockBank.Infrastructure
COPY api/MockBank.Api api/MockBank.Api
RUN dotnet publish api/MockBank.Api/MockBank.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "MockBank.Api.dll"]
