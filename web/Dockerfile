# AI Hub web — multi-stage build, Next.js standalone output, non-root runtime.
# All configuration is runtime env (see .env.example); nothing is baked into the image.

FROM node:24-alpine AS deps
WORKDIR /app
RUN apk add --no-cache libc6-compat
COPY package.json package-lock.json ./
COPY scripts/extend-auth-checks.mjs ./scripts/
RUN npm ci --no-audit --no-fund

FROM node:24-alpine AS build
WORKDIR /app
ARG NEXT_OUTPUT=standalone
ENV NEXT_TELEMETRY_DISABLED=1 NEXT_OUTPUT=${NEXT_OUTPUT}
COPY --from=deps /app/node_modules ./node_modules
COPY . .
# API types are generated from ../contracts and committed (src/lib/api/schema.d.ts),
# so the build context is just aihub/web.
RUN npm run build

FROM deps AS production
ENV NODE_ENV=production NEXT_TELEMETRY_DISABLED=1 NEXT_OUTPUT=server PORT=3000
COPY --from=build --chown=node:node /app/.next ./.next
COPY --from=build /app/public ./public
COPY --from=build /app/next.config.ts ./next.config.ts
COPY --from=build /app/src/i18n/request.ts ./src/i18n/request.ts
USER node
EXPOSE 3000
CMD ["npm", "start", "--", "--hostname", "0.0.0.0"]

FROM node:24-alpine AS runtime
WORKDIR /app
ENV NODE_ENV=production \
    NEXT_TELEMETRY_DISABLED=1 \
    PORT=3000 \
    HOSTNAME=0.0.0.0 \
    AIHUB_API_URL=http://localhost:5080/api/v1 \
    AIHUB_API_INTERNAL_URL=http://aihub-api:8080/api/v1 \
    AIHUB_MOCK_API=false \
    AIHUB_TASK_EVENTS_TRANSPORT=sse \
    AUTH_URL=http://localhost:3000 \
    AUTH_TRUST_HOST=true \
    AUTH_KEYCLOAK_ISSUER=http://auth.lvh.me:8180/realms/iso \
    AUTH_KEYCLOAK_ID=aihub-web
# AUTH_SECRET and AUTH_KEYCLOAK_SECRET must be provided at `docker run` / compose time.
RUN addgroup -S -g 1001 nodejs && adduser -S -u 1001 -G nodejs nextjs
COPY --from=build --chown=nextjs:nodejs /app/public ./public
COPY --from=build --chown=nextjs:nodejs /app/.next/standalone ./
COPY --from=build --chown=nextjs:nodejs /app/.next/static ./.next/static
USER nextjs
EXPOSE 3000
CMD ["node", "server.js"]
