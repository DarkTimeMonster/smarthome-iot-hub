# Stage 1: Build & Publish (.NET 10 SDK)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project files first for Docker layer caching
COPY SmartHome.Domain/SmartHome.Domain.csproj SmartHome.Domain/
COPY SmartHome.DAL/SmartHome.DAL.csproj SmartHome.DAL/
COPY SmartHome.DeviceGateway/SmartHome.DeviceGateway.csproj SmartHome.DeviceGateway/
COPY SmartHome.Application/SmartHome.Application.csproj SmartHome.Application/
COPY SmartHome.Web/SmartHome.Web.csproj SmartHome.Web/

RUN dotnet restore SmartHome.Web/SmartHome.Web.csproj

# Copy source code and publish Release build
COPY SmartHome.Domain/ SmartHome.Domain/
COPY SmartHome.DAL/ SmartHome.DAL/
COPY SmartHome.DeviceGateway/ SmartHome.DeviceGateway/
COPY SmartHome.Application/ SmartHome.Application/
COPY SmartHome.Web/ SmartHome.Web/

RUN dotnet publish SmartHome.Web/SmartHome.Web.csproj -c Release -o /app/publish --no-restore

# Stage 2: Lean ASP.NET Core 10 Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=8080
ENV SmartHome__BackupDirectory=/app/data/backups
ENV DATA_PROTECTION_DIR=/app/data/keys

RUN mkdir -p /app/data/backups /app/data/keys

COPY --from=build /app/publish .

EXPOSE 8080

ENTRYPOINT ["dotnet", "SmartHome.Web.dll"]
