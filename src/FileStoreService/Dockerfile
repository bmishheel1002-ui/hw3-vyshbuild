FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY FileStoreService.csproj ./
RUN dotnet restore FileStoreService.csproj
COPY . ./
RUN dotnet publish FileStoreService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "FileStoreService.dll"]
