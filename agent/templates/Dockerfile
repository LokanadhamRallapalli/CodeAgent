FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY src/__Service__/__Service__.csproj src/__Service__/
RUN dotnet restore src/__Service__
COPY src src
RUN dotnet publish src/__Service__ -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "__Service__.dll"]
