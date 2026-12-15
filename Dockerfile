FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["Flowverge.Api/Flowverge.Api.csproj", "Flowverge.Api/"]
RUN dotnet restore "Flowverge.Api/Flowverge.Api.csproj"

COPY . .
WORKDIR "/src/Flowverge.Api"
RUN dotnet publish "Flowverge.Api.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "Flowverge.Api.dll"]
