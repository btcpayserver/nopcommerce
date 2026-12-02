# Builds nopCommerce 4.90.x with the BTCPayServer payment plugin preinstalled.
# The plugin source (this repo) is compiled against a pinned nopCommerce
# release inside the core source tree, then the whole Nop.Web app is
# published with the plugin output in /app/Plugins/Payments.BTCPayServer.
ARG NOPCOMMERCE_VERSION=release-4.90.8
# nopCommerce 5.00 requires .NET 10: build with DOTNET_SDK=10.0-alpine
ARG DOTNET_SDK=9.0-alpine
# runtime image matching the built app (ASPNET_RUNTIME=10.0-alpine for 5.00)
ARG ASPNET_RUNTIME=9.0-alpine

# Fetch the nopCommerce source tree the plugin builds against
FROM alpine/git AS nopcommerce-src
ARG NOPCOMMERCE_VERSION
WORKDIR /nop
RUN git clone --depth 1 --branch "${NOPCOMMERCE_VERSION}" https://github.com/nopSolutions/nopCommerce.git .

# Build the full solution (core + all bundled plugins + this plugin)
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_SDK} AS build
ARG NOPCOMMERCE_VERSION
WORKDIR /src
COPY --from=nopcommerce-src /nop/src .
COPY . /src/Plugins/Payments.BTCPayServer/
# NB: the csproj file name is Nop.Plugin.Payments.BtcPayServer.csproj (BtcPay,
# not BTCPay) while plugin.json declares Nop.Plugin.Payments.BTCPayServer.dll.
# On case-insensitive filesystems that mismatch is invisible; on Linux the
# built DLL must be renamed to match the descriptor or nopCommerce cannot
# load the plugin.
RUN dotnet sln NopCommerce.sln add Plugins/Payments.BTCPayServer/Nop.Plugin.Payments.BtcPayServer.csproj
RUN dotnet build NopCommerce.sln --no-incremental -c Release

# Publish Nop.Web; the Plugins/** include in Nop.Web.csproj ships the plugin
WORKDIR /src/Presentation/Nop.Web
RUN dotnet publish Nop.Web.csproj -c Release -o /app/published

WORKDIR /app/published
# Align the plugin assembly name with plugin.json's FileName (case mismatch
# between the csproj name and the descriptor, see note above).
RUN PLUGDIR=/app/published/Plugins/Payments.BTCPayServer \
    && if [ -f "$PLUGDIR/Nop.Plugin.Payments.BtcPayServer.dll" ] && [ ! -f "$PLUGDIR/Nop.Plugin.Payments.BTCPayServer.dll" ]; then \
           cp "$PLUGDIR/Nop.Plugin.Payments.BtcPayServer.dll" "$PLUGDIR/Nop.Plugin.Payments.BTCPayServer.dll"; \
       fi \
    && mkdir logs bin \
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
FROM mcr.microsoft.com/dotnet/aspnet:${ASPNET_RUNTIME:-9.0-alpine} AS runtime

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
