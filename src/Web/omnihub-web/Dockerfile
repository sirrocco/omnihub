# syntax=docker/dockerfile:1

FROM node:22-alpine AS build
WORKDIR /app

COPY src/Web/omnihub-web/package.json src/Web/omnihub-web/package-lock.json ./
RUN npm ci

COPY src/Web/omnihub-web/ ./
RUN npm run build -- --configuration production

FROM nginxinc/nginx-unprivileged:1.27-alpine AS runtime

COPY src/Web/omnihub-web/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build --chown=101:101 /app/dist/omnihub-web/browser /usr/share/nginx/html

EXPOSE 8080

HEALTHCHECK --interval=15s --timeout=3s --start-period=5s --retries=3 \
    CMD wget -qO- http://127.0.0.1:8080/health || exit 1
