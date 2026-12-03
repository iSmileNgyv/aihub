FROM rust:1-bookworm AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN cargo fetch
FROM dependencies AS build
RUN cargo build --release --target-dir /target && set -- $(find /target/release -maxdepth 1 -type f -executable); test "$#" -eq 1 && cp "$1" /app-binary
FROM debian:bookworm-slim
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates libssl3 && rm -rf /var/lib/apt/lists/*
COPY --from=build /app-binary /app
USER 65532
ENTRYPOINT ["/app"]
