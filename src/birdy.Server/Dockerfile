# Build from the repository root: docker build -f src/birdy.Server/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/birdy.Server/birdy.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV BIRDY_LIBRARY=/library
EXPOSE 8080
VOLUME /library
ENTRYPOINT ["dotnet", "birdy.Server.dll"]
