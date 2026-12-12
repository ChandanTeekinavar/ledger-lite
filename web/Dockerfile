# syntax=docker/dockerfile:1
# LedgerLite web UI: static React build served by nginx. Build context: ./web
# The browser calls /api on the same origin, so one build works in every environment.
# nginx proxies /api to $API_UPSTREAM; in Kubernetes an ingress/Gateway can do that instead.

# ---- build: install exact versions from package-lock.json and build ----
# The output is static files, so build on the native architecture (no emulation).
FROM --platform=$BUILDPLATFORM node:26.14.0-alpine3.25 AS build
WORKDIR /src
COPY package.json package-lock.json .npmrc ./
RUN npm ci --no-audit --no-fund
COPY index.html vite.config.js ./
COPY public ./public
COPY src ./src
# Leave VITE_API_BASE_URL empty (same-origin /api). Pass --build-arg only to point at another origin.
ARG VITE_API_BASE_URL=""
ENV VITE_API_BASE_URL=${VITE_API_BASE_URL}
RUN npm run build

# ---- runtime: unprivileged nginx (non-root, port 8080) ----
FROM nginxinc/nginx-unprivileged:1.31.7-alpine3.24-slim
ENV API_UPSTREAM=http://api:8000 \
    NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1
COPY docker/default.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /src/dist /usr/share/nginx/html
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=3s --start-period=5s --retries=3 \
  CMD wget -q -O /dev/null http://127.0.0.1:8080/ || exit 1
