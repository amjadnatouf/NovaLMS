FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
ARG SERVICE_TYPE=api

COPY . .
RUN if [ "$SERVICE_TYPE" = "blazor" ]; then \
      dotnet restore "LMS.Blazor/LMS.Blazor/LMS.Blazor.csproj" && \
      dotnet publish "LMS.Blazor/LMS.Blazor/LMS.Blazor.csproj" --configuration Release --output /app/publish --no-restore; \
    else \
      dotnet restore "LMS.API/LMS.API.csproj" && \
      dotnet publish "LMS.API/LMS.API.csproj" --configuration Release --output /app/publish --no-restore; \
    fi

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS final
WORKDIR /app
ARG SERVICE_TYPE=api
ENV SERVICE_TYPE=$SERVICE_TYPE
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

COPY --from=build /app/publish .
ENTRYPOINT ["sh", "-c", "if [ \"$SERVICE_TYPE\" = \"blazor\" ]; then dotnet LMS.Blazor.dll; else dotnet LMS.API.dll; fi"]
