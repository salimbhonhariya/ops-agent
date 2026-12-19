# Build from the repository root: docker build -f src/McpServer/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/Shared/OpsAgent.Shared.csproj src/Shared/
COPY src/McpServer/OpsAgent.McpServer.csproj src/McpServer/
RUN dotnet restore src/McpServer/OpsAgent.McpServer.csproj
COPY src/Shared/ src/Shared/
COPY src/McpServer/ src/McpServer/
RUN dotnet publish src/McpServer/OpsAgent.McpServer.csproj --configuration Release --no-restore --output /out

# Chiseled image: no shell or package manager, and runs as a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /out ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "OpsAgent.McpServer.dll"]
