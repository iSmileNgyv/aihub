FROM node:22-alpine AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN if [ -f package-lock.json ] || [ -f npm-shrinkwrap.json ]; then npm ci --include=dev; else npm install --include=dev --no-package-lock; fi
FROM dependencies AS build
RUN npm run build && test -f dist/index.html && mv dist /out
FROM caddy:2-alpine
COPY --from=build /out/ /srv/
RUN printf '%s\n' '{' '  admin off' '}' ':4321 {' '  root * /srv' '  try_files {path} /index.html' '  file_server' '}' > /etc/caddy/Caddyfile
