# Dockerfile hạ tầng ứng dụng FruitShop (ASP.NET Core 8 MVC) - Chương 13 Image Backup
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY ["FruitShop.csproj", "./"]
RUN dotnet restore "FruitShop.csproj"
COPY . .
RUN dotnet publish "FruitShop.csproj" -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
EXPOSE 8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "FruitShop.dll"]
