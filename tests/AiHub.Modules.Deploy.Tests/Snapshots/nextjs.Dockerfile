FROM node:22-alpine AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN if [ -f package-lock.json ] || [ -f npm-shrinkwrap.json ]; then npm ci --include=dev; else npm install --include=dev --no-package-lock; fi
FROM dependencies AS build
RUN node_modules/.bin/next build && npm prune --omit=dev && mkdir /out && cp -a . /out/
FROM node:22-alpine
WORKDIR /app
COPY --from=build --chown=node:node /out/ ./
ENV NODE_ENV=production
USER node
CMD ["./node_modules/.bin/next", "start", "--hostname", "0.0.0.0"]
