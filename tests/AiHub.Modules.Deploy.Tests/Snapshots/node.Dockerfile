FROM node:22-alpine AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN if [ -f package-lock.json ] || [ -f npm-shrinkwrap.json ]; then npm ci --include=dev; else npm install --include=dev --no-package-lock; fi
FROM dependencies AS build
RUN npm run build --if-present && node -e 'const p = require("./package.json"); const fs = require("node:fs"); const start = p.scripts?.start; if (start && /^node +[\w./@=-]+(?: +[\w./@=-]+)*$/.test(start)) fs.writeFileSync("/entry", start); else if (!start) { const file = [p.main, "server.js", "index.js", "app.js"].find(f => f && /^[\w./-]+$/.test(f) && fs.existsSync(f)); if (!file) process.exit(1); fs.writeFileSync("/entry", "node " + file); } else process.exit(1);' && npm prune --omit=dev && mkdir /out && cp -a . /out/ && mv /entry /out/.aihub-start
FROM node:22-alpine
WORKDIR /app
COPY --from=build --chown=node:node /out/ ./
ENV NODE_ENV=production
USER node
CMD ["sh", "-c", "exec sh -c \"exec $(cat .aihub-start)\""]
