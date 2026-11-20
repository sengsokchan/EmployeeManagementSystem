FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY HrManagementSystem.Api.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# Built-in non-root user of the .NET 8 images; port 5088 needs no root.
USER app
EXPOSE 5088
ENTRYPOINT ["dotnet", "HrManagementSystem.Api.dll"]
