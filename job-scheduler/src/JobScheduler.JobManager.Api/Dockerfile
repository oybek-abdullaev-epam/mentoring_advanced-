# The build context is job-scheduler/ (not this folder): the build needs the root props and json files.
# Every referenced project's csproj is copied before restore, so the restore layer stays cached.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/JobScheduler.JobManager.Api/JobScheduler.JobManager.Api.csproj src/JobScheduler.JobManager.Api/
COPY src/JobScheduler.JobManager/JobScheduler.JobManager.csproj src/JobScheduler.JobManager/
COPY src/JobScheduler.Messaging/JobScheduler.Messaging.csproj src/JobScheduler.Messaging/
COPY src/JobScheduler.Dal/JobScheduler.Dal.csproj src/JobScheduler.Dal/
RUN dotnet restore src/JobScheduler.JobManager.Api/JobScheduler.JobManager.Api.csproj -p:UseAppHost=false
COPY src/ src/
RUN dotnet publish src/JobScheduler.JobManager.Api/JobScheduler.JobManager.Api.csproj -c Release -o /app --no-restore -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "JobScheduler.JobManager.Api.dll"]
