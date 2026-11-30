# Builds nopCommerce 4.90.x with the BTCPayServer payment plugin preinstalled.
# The plugin source (this repo) is compiled against a pinned nopCommerce
# release inside the core source tree, then the whole Nop.Web app is
# published with the plugin output in /app/Plugins/Payments.BTCPayServer.
ARG NOPCOMMERCE_VERSION=release-4.90.8

# Fetch the nopCommerce source tree the plugin builds against
FROM alpine/git AS nopcommerce-src
ARG NOPCOMMERCE_VERSION
WORKDIR /nop
RUN git clone --depth 1 --branch "${NOPCOMMERCE_VERSION}" https://github.com/nopSolutions/nopCommerce.git .

# Build the full solution (core + all bundled plugins + this plugin)
FROM mcr.microsoft.com/dotnet/sdk:9.0-alpine AS build
ARG NOPCOMMERCE_VERSION
WORKDIR /src
COPY --from=nopcommerce-src /nop/src .
COPY . /src/Plugins/Payments.BTCPayServer/
RUN dotnet sln NopCommerce.sln add Plugins/Payments.BTCPayServer/Nop.Plugin.Payments.BTCPayServer.csproj
RUN dotnet build NopCommerce.sln --no-incremental -c Release

# Publish Nop.Web; the Plugins/** include in Nop.Web.csproj ships the plugin
WORKDIR /src/Presentation/Nop.Web
RUN dotnet publish Nop.Web.csproj -c Release -o /app/published

WORKDIR /app/published
RUN mkdir logs bin \
    && chmod 775 App_Data \
                 App_Data/DataProtectionKeys \
                 bin \
                 logs \
                 Plugins \
                 wwwroot/bundles \
                 wwwroot/db_backups \
                 wwwroot/files/exportimport \
                 wwwroot/icons \
                 wwwroot/images \
                 wwwroot/images/thumbs \
                 wwwroot/images/uploaded \
                 wwwroot/sitemaps

# Runtime image (mirrors the official nopCommerce Dockerfile for 4.90.x)
FROM mcr.microsoft.com/dotnet/aspnet:9.0-alpine AS runtime

# add globalization support
RUN apk add --no-cache icu-libs icu-data-full
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

# installs required packages
RUN apk add tiff --no-cache --repository http://dl-3.alpinelinux.org/alpine/edge/main/ --allow-untrusted \
    && apk add libgdiplus --no-cache --repository http://dl-3.alpinelinux.org/alpine/edge/community/ --allow-untrusted \
    && apk add libc-dev tzdata gcompat --no-cache

WORKDIR /app

COPY --from=build /app/published .

ENV ASPNETCORE_URLS=http://+:80
EXPOSE 80

ENTRYPOINT ["dotnet", "Nop.Web.dll"]
