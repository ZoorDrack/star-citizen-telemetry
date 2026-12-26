FROM node:24-alpine AS base
RUN npm install --global pnpm@11.25.0
WORKDIR /app

FROM base AS server-deps
COPY apps/server/package.json apps/server/pnpm-lock.yaml ./
RUN pnpm install --prod --frozen-lockfile --ignore-scripts

FROM base AS web-build
COPY apps/web/package.json apps/web/pnpm-lock.yaml ./
RUN pnpm install --frozen-lockfile --ignore-scripts
COPY apps/web/tsconfig.json apps/web/index.html ./
COPY apps/web/src ./src
RUN pnpm run build

FROM node:24-alpine AS server
WORKDIR /relay/apps/server
ENV NODE_ENV=production
COPY --chown=node:node --from=server-deps /app/ ./
COPY --chown=node:node apps/server/src ./src
COPY --chown=node:node apps/server/migrations ./migrations
COPY --chown=node:node docs/platform/relay.proto /relay/docs/platform/relay.proto
COPY --chown=node:node third_party/sc-sdk /relay/third_party/sc-sdk
USER node
CMD ["node", "src/main.ts"]

FROM caddy:2-alpine AS web
COPY infrastructure/Caddyfile /etc/caddy/Caddyfile
COPY infrastructure/start-web.sh /etc/caddy/start-web.sh
COPY --from=web-build /app/dist/ /srv/
CMD ["sh", "/etc/caddy/start-web.sh"]
