# Build from the repository root: docker build -f src/AgentApi/Dockerfile .
FROM node:26-alpine AS web
WORKDIR /web
COPY src/Web/package.json src/Web/package-lock.json ./
RUN npm ci --no-fund --no-audit
COPY src/Web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/Shared/OpsAgent.Shared.csproj src/Shared/
COPY src/AgentApi/OpsAgent.AgentApi.csproj src/AgentApi/
RUN dotnet restore src/AgentApi/OpsAgent.AgentApi.csproj
COPY src/Shared/ src/Shared/
COPY src/AgentApi/ src/AgentApi/
RUN dotnet publish src/AgentApi/OpsAgent.AgentApi.csproj --configuration Release --no-restore --output /out

# Chiseled image: no shell or package manager, and runs as a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /out ./
COPY --from=web /web/dist ./wwwroot
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "OpsAgent.AgentApi.dll"]
