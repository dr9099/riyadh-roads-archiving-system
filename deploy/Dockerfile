FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Directory.Build.props NuGet.config ./
COPY src/Riyadh.Archive.Core/ src/Riyadh.Archive.Core/
COPY src/Riyadh.Archive.Server/ src/Riyadh.Archive.Server/
RUN dotnet publish src/Riyadh.Archive.Server -c Release -o /out --self-contained false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_HTTP_PORTS=8080 ASPNETCORE_ENVIRONMENT=Production
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet","Riyadh.Archive.Server.dll"]
