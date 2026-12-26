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
WORKDIR /app
ENV NODE_ENV=production
COPY --chown=node:node --from=server-deps /app/ ./
COPY --chown=node:node apps/server/src ./src
COPY --chown=node:node apps/server/migrations ./migrations
USER node
CMD ["node", "src/main.ts"]

FROM caddy:2-alpine AS web
COPY infrastructure/Caddyfile /etc/caddy/Caddyfile
COPY --from=web-build /app/dist/ /srv/
