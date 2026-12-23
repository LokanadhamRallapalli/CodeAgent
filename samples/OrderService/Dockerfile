FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY src/OrderService/OrderService.csproj src/OrderService/
RUN dotnet restore src/OrderService
COPY src src
RUN dotnet publish src/OrderService -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "OrderService.dll"]
