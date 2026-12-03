FROM dunglas/frankenphp:1-php8.4-bookworm AS runtime-base
RUN install-php-extensions pdo_mysql pdo_pgsql intl zip mbstring @composer
FROM runtime-base AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN :
FROM dependencies AS build
RUN mkdir /out && cp -a . /out/ && cd /out && composer install --no-dev --no-interaction --prefer-dist --optimize-autoloader
FROM runtime-base AS runtime
WORKDIR /app
COPY --from=build /out/ ./
ENV APP_ENV=production APP_DEBUG=false
ENTRYPOINT ["sh", "-c", "php artisan config:cache && exec frankenphp php-server --root public --listen :4321"]
