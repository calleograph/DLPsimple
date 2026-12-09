FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY server/DlpSimple.Server.csproj server/packages.lock.json server/
RUN dotnet restore server/DlpSimple.Server.csproj --locked-mode
COPY server/ server/
RUN dotnet publish server/DlpSimple.Server.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
LABEL org.opencontainers.image.title="DLPsimple" \
      org.opencontainers.image.source="https://github.com/calleograph/DLPsimple" \
      org.opencontainers.image.licenses="Apache-2.0"
RUN apt-get update && apt-get install -y --no-install-recommends tesseract-ocr tesseract-ocr-rus tesseract-ocr-eng libldap2 poppler-utils smbclient weasyprint fonts-dejavu-core && rm -rf /var/lib/apt/lists/* \
    && install -d -o app -g app -m 0750 /var/lib/dlpsimple /var/lib/dlpsimple/releases /var/lib/dlpsimple/operations/requests /var/lib/dlpsimple/operations/reports
WORKDIR /app
COPY --from=build /out/ .
ARG DLP_COMMIT=development
ENV ASPNETCORE_HTTP_PORTS=8080 DLP_DATA_DIR=/var/lib/dlpsimple DLP_COMMIT=$DLP_COMMIT
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "DlpSimple.Server.dll"]
