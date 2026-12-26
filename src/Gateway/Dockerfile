FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Gateway.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# /data keeps the block list; the app user must be able to write to it.
RUN mkdir /data && chown app /data
USER app
EXPOSE 5080
ENTRYPOINT ["dotnet", "Gateway.dll"]
