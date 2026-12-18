FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/MemeSearch/MemeSearch.csproj src/MemeSearch/
RUN dotnet restore src/MemeSearch/MemeSearch.csproj
COPY src/MemeSearch/ src/MemeSearch/
RUN dotnet publish src/MemeSearch/MemeSearch.csproj --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
RUN mkdir -p /data/staging && chown -R "$APP_UID" /data
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "MemeSearch.dll"]
CMD ["bot"]
