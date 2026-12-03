FROM node:24-bookworm-slim
WORKDIR /app
ENV NODE_ENV=production PLAYWRIGHT_BROWSERS_PATH=/opt/playwright
COPY browser-runner/package.json browser-runner/package-lock.json ./
RUN npm ci --omit=dev --no-audit --no-fund \
    && npx playwright install --with-deps chromium \
    && install -d -o node -g node -m 0700 /data \
    && rm -rf /var/lib/apt/lists/*
COPY browser-runner/*.mjs ./
COPY contracts/project/ui-test.schema.json /contracts/project/ui-test.schema.json
USER node
CMD ["node", "main.mjs"]
