FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY api/MerchantSimulator/MerchantSimulator.csproj api/MerchantSimulator/
RUN dotnet restore api/MerchantSimulator/MerchantSimulator.csproj

COPY api/MerchantSimulator api/MerchantSimulator
RUN dotnet publish api/MerchantSimulator/MerchantSimulator.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "MerchantSimulator.dll"]
