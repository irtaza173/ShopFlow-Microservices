# One Dockerfile for every service: docker build --build-arg PROJECT=src/Services/Catalog.API/Catalog.API.csproj .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY . .
RUN dotnet publish "$PROJECT" -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG DLL
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    APP_DLL=${DLL}
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "dotnet $APP_DLL"]
