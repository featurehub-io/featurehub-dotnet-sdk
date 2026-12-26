# The example todo server, which the end-to-end tests run against: ToDoWebApi, or with
# --build-arg TODO_SERVER=ToDoWebApiOpenFeature the one that only uses OpenFeature. It is configured with environment
# variables: FEATUREHUB_EDGE_URL and FEATUREHUB_CLIENT_API_KEY, and any of the SDK's others.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build

ARG TODO_SERVER=ToDoWebApi

WORKDIR /src
COPY README.md ./
COPY FeatureHubSDK/ FeatureHubSDK/
COPY ToDoWebApi/ ToDoWebApi/
COPY ToDoWebApiOpenFeature/ ToDoWebApiOpenFeature/
RUN dotnet publish $TODO_SERVER/$TODO_SERVER.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0

ARG TODO_SERVER=ToDoWebApi
ENV TODO_SERVER=$TODO_SERVER

WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_URLS=http://0.0.0.0:8099
EXPOSE 8099
CMD ["sh", "-c", "exec dotnet $TODO_SERVER.dll"]
