FROM php:8.3-cli
RUN apt-get update \
 && apt-get install -y --no-install-recommends libpq-dev \
 && docker-php-ext-install pdo_pgsql \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY Data/Sql/schema.sql /app/Data/Sql/schema.sql
COPY importer/ /app/importer/
WORKDIR /app/importer
ENTRYPOINT ["php", "watchly-import.php"]
CMD ["help"]
