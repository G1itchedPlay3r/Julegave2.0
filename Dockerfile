FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY ["ClassOne'/ClassOne'.csproj", "ClassOne'/"]
RUN dotnet restore "ClassOne'/ClassOne'.csproj"
COPY ["ClassOne'/", "ClassOne'/"]
RUN dotnet publish "ClassOne'/ClassOne'.csproj" -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS final
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    CLASSONE_DATABASE_PATH=/data/people.db \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
RUN mkdir /data && chown app:app /data
COPY --from=build /app/publish .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "ClassOne.dll"]
CMD ["--web-only"]
