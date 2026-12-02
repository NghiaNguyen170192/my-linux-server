# syntax=docker/dockerfile:1
# Merchant Suite function app (NQTN Fundraising), source vendored from Fundraising/functions.
# Build context is the folder that holds the solution or project.
#   docker build --build-arg PROJECT=src/MyApp/MyApp.csproj -t myapp .
ARG PROJECT=NQTN.Fundraising.MerchantSuite.csproj

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG PROJECT
WORKDIR /src
COPY . .
RUN dotnet publish "${PROJECT}" -c Release -o /home/site/wwwroot

FROM mcr.microsoft.com/azure-functions/dotnet-isolated:4-dotnet-isolated8.0
ARG APP_VERSION=dev
ENV AzureWebJobsScriptRoot=/home/site/wwwroot \
    AzureFunctionsJobHost__Logging__Console__IsEnabled=true \
    FUNCTIONS_WORKER_RUNTIME=dotnet-isolated \
    APP_VERSION=${APP_VERSION}
COPY --from=build /home/site/wwwroot /home/site/wwwroot
# The Functions host listens on port 80 inside the container.
EXPOSE 80
