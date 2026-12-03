FROM golang:1.25-alpine AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN go mod download
FROM dependencies AS build
RUN CGO_ENABLED=0 go build -trimpath -o /app-binary .
FROM scratch
COPY --from=build /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/
COPY --from=build /app-binary /app
USER 65532:65532
ENTRYPOINT ["/app"]
