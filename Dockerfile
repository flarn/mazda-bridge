FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /work
COPY Directory.Build.props global.json ./
COPY src/MazdaBridge/MazdaBridge.csproj src/MazdaBridge/
RUN dotnet restore src/MazdaBridge
COPY src/ src/
RUN dotnet publish src/MazdaBridge -c Release --no-restore -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
RUN mkdir /data && chown app:app /data && chmod 700 /data
COPY --from=build /publish/ ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "MazdaBridge.dll"]
